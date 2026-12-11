# Plan 0181 — Windows Deferred with camera depth of field

- **Spec:** [Spec 0181](../specs/0181-windows-deferred-depth-of-field.md)
- **ADR:** [ADR 0228](../adr/0228-deferred-depth-of-field-composition-and-budget.md)
- **Status:** Approved
- **Author:** Codex
- **Joint Human Review:** Atlantis maintainer, 2026-12-11, confirmed joint approval of Spec 0181 and Plan 0181 and acceptance of ADR 0228 after design [PR #527](https://github.com/slmao/Atlantis/pull/527) merged. The same instruction authorizes Windows implementation, verification, the 20-run sampling budget, and an implementation PR.

## Objective

Admit the existing far-focus effect on Windows Deferred views. Demonstrate
the agreed close-up image result, AO/TAA coexistence, Off compatibility and
safe behavior at the retained allocation cap.

## Milestones / Task Breakdown

1. Freeze a matching baseline from merged #526. Reuse the 0173 camera
   registration, sample boxes and Unity frame provenance. Record the reference
   path and initial refusal for an active Deferred DoF request.
2. Integrate the existing gather and move the Deferred continuation after it.
   Bind authoritative D32 and prove the links from TAA to DoF to Blend, with
   and without optional passes. Keep the existing shader and authoring fields.
3. Stage and account for live gather preparation. Extend the existing view
   transaction and isolated capture preparation to preserve authored effects
   and valid live history on fallback. Test resource refusal and reentry.
4. Run the locked image, motion, persistence, fallback and Windows Vulkan
   checks. Run the paired sample and applicable formal gate on the final
   eligible candidate. Submit the implementation PR with evidence and visual
   review entry points.

## Files / Modules Touched (expected)

| Owner | Scope |
| --- | --- |
| Runtime | `src/runtime/src/deferred_frame.cpp`, `runtime_application.cpp`, `frame_capture.cpp` and `src/runtime/include/atlantis/runtime/runtime_application.h`. Update the private lens setup, resource accounting, effective path and capture routing. Reuse typed factories. |
| Renderer | `src/renderer/src/renderer.cpp` and its existing frame-input declarations as needed for dependency and binding changes. Reuse the shipped far gather, the current HDR formats and current RenderGraph/RHI states. |
| Verification and documentation | Existing Runtime, Renderer, RenderGraph, Vulkan and image-regression fixtures. Reuse the 0173 predictor and ROI scripts, 0179 AO depth witnesses, and 0180 track and fault entry points. Record as-built behavior, settings and receipts in the implementation review. |

## Sequencing & Dependencies

Begin code after joint human approval and merge. This slice builds on
[Spec 0173](../specs/0173-camera-depth-of-field.md), the Windows view contract
in [0178](../specs/0178-windows-deferred-frame-integration.md), AO coexistence
in [0179](../specs/0179-windows-deferred-ambient-occlusion.md) and TAA
coexistence in [0180](../specs/0180-windows-deferred-temporal-antialiasing.md).

## Frozen fixtures

- **Image target.** Use `D:/BistroUnity/Logs/RenderDoc/Bistro-GameView-DX11.rdc`,
  Main Camera at 691×343 and 19.2647° vertical FOV. The archived Unity
  comparison uses E36441 and E36621 at the same pre-exposure. In Atlantis
  load the recorded world matrix and 0.10/100 m near/far, use +2.25 EV and
  the existing Reinhard/sRGB output, and hold scene, daylight and materials
  fixed. Use 6.0 m focus, 0.15 m⁻¹ transition and 1.32 px at 343 px height.
  The deterministic four-arm comparison keeps AO, TAA, Bloom, shadow
  grading and LUT Off and preserves the same authored Blend draws.
  [Settings](../images/0173/settings.json) · [Unity and Atlantis sample boxes](../images/0173/README.md#results).
- **Motion and pressure.** At the same old close-up pose, use AO and TAA
  On, with Bloom active as a consumer check. Play the same stationary,
  0.15 m camera-right slide and held-final sequence in DoF Off/On, using
  24 held, 48 slide and 24 settled frames after 16 matched history warmup frames.
  Keep camera orientation, lens, lighting and all unrelated effects fixed.
  Use the source 0179 03 filtered-depth case at 1920×1080 to exercise the
  packed all-on live budget. Retain the reduced 03 witness for AO main-depth
  reuse. [Existing far-focus motion check](../images/0173/implementation/README.md#additional-pc-validation)
  · [AO depth witnesses](../images/0179/README.md#locked-images-and-depth).
- **Off fixtures.** Use the 1920×1080 01 corner overlook, 02 scooter at
  26°, 03 terrace/arcade, 04 bar and 05 dining settings registered to
  `Camera-Positions.csv` in `D:/BistroUnity/Logs/RenderDoc/Bistro-DX11-NoDOF`.
  Preserve the indoor fills and original rendering settings. Reuse the
  fixture sources and same-path baseline procedure from Plan 0173.
  [Delivered fixture hashes](../images/0173/implementation/off-regression.json).

## Verification Checklist

- [ ] **R1 · Actual route and authoring.** Record effective path, AO/TAA/DoF
  disposition, extent and reason in live, Editor, headless and independent
  capture entry points. Toggle DoF, change focus, Apply, Save and reopen the
  same editable scene. Verify lens values survive and preserve active-camera
  switching and pose-override behavior. Exercise incompatible SSGI and
  planar requests through their existing Forward routes.
- [ ] **R2 · Frame bindings.** Capture actual Vulkan Forward/Deferred ×
  DoF Off/On for the old shot. Record the main D32, pre-gather HDR, gather
  output, pre-Bloom RGB and final color with event numbers and resource IDs.
  For the corresponding Off measurement, use HDR after the last opaque
  draw in Forward and after `DeferredResolve` in Deferred, before Blend.
  With AO/TAA both active, trace the main and filtered depth cases and a
  covered Mask witness. Confirm TAA writes the history read by DoF. For the
  same path, phase and inputs, verify that switching DoF leaves pre-DoF
  history and current D32 unchanged. Confirm one Blend continuation, depth
  read-only and before Bloom. Include a no-Blend fixture and a Blend overlap
  with opaque geometry that checks depth order and sharp transparent edges.
- [ ] **R3 · Picture and motion.** Export Unity and Atlantis linear HDR at
  the comparable boundaries. Compute 0173 normalized Sobel and Rec.709 Y
  deltas separately within each Atlantis route, and compare to Unity's
  reference deltas. Check the same paint highlight and handlebar crops and
  the synthetic depth edge for foreground tap rejection. Review the whole
  frame, retained sky, thin edges and the matched motion tracks. Preserve
  native captures and crops, and record actual human feedback separately.
- [ ] **R4 · Pressure and isolation.** Exercise the 1080p all-on transition
  and enforce the typed cap while both depths are resident and after one is
  released. Force a DoF-only allocation or pipeline refusal after preparing
  the shared attachments. Verify released bytes, stable reason, the matching
  explicit Forward image when available, and preserved AO/TAA when DoF is
  neutral. Verify cold reentry after the fault clears. Request a private
  691×343 screenshot while a reduced live view accumulates history. Repeat
  with forced scratch failure and under 1080p pressure. Compare the next
  live history index, input and output against a run without a screenshot.
- [ ] **R5 · Off.** On all frozen scenes compare baseline and candidate in
  matching effective routes, with decoded RGB exact. Compare main D32 and
  pre-output HDR for representative Deferred controls. Check absent,
  explicit and restored Off, zero radius, no DoF allocation or graph work,
  and no sampled depth requested only by the absent effect. If an isolated
  1080p capture falls back, capture the actual live Deferred view as a
  separate Off control and retain the fallback receipt.
- [ ] **R6/R7 · Verification and timing.** Build and run affected native and
  image tests plus Windows Vulkan Validation Layers for live, headless,
  resize, odd extent, retry, teardown and independent capture. Report
  actual per-allocation bytes and the peak through resize, partial allocation
  and capture, including the previous/new depth, DoF, history and existing
  Blend ownership. Report host readback separately. Time only after the
  functional, Vulkan and technical image preflight passes.

## Windows sampling budget and stop conditions

Use the RX 7900 XT Windows reference PC, mains power, Release Vulkan GPU
timestamps, FIFO 60 Hz, logical processor 7 and the repository quiet-window
checks. Freeze shader, executable, fixture, display and driver inputs.
Disable validation, RenderDoc, readback, overlays and Tracy for timing.

At 1920×1080 reuse the 0173 cost fixture, with the old close-up pose and
19.2647° vertical FOV at 16:9, and visible Blend draws throughout. Discard
one 60 s preheat in Deferred with AO, TAA and DoF Off. Take five adjacent
alternating DoF Off/On pairs with AO/TAA both Off, then five with AO and
TAA both On. Keep Bloom and output settings fixed to the cost fixture and
check effective Deferred and every requested effect before starting each
block. Use 120 warmup and 300 measured frames per run. This proposes
**20 timed runs** plus the discarded preheat.

Stop at the proposed budget or at the first refused, invalid or mismatched
run, including preheat. Preserve raw series, process exit codes, an incomplete
pair and the first refusal. A valid overrun remains evidence. A missing
prerequisite stops the affected sampling. Any replacement or extra run needs
a separately approved budget.

Decide from the median of five within-pair `gpu_span_ms` P95 differences,
covering the first scene GPU work through shared output, outside WSI wait
and readback. Report DoF gather and Blend continuation times along with
opaque lighting, AO/TAA and post. Keep nested markers out of sums. The prior
Forward DoF increment was +0.219 ms. The proposed 1.25 ms limit retains the
0173 budget and must be measured on Deferred. [Prior paired result](../images/0173/implementation/README.md#formal-gate-and-enabling-cost).

Run `atlantis_runtime --gate --applies` on the final candidate and, if selected,
one independent `atlantis_runtime --gate --json` under the original Windows
default-Forward protocol, baseline and tolerances. Preserve the raw verdict
and exit code. [Performance process](../process/performance-contract.md).

## Rollback Plan

Revert the composition and admission slice to restore the `effect-dof`
Forward selection. Existing saved lens fields remain usable through 0173.

## Definition of Done

Follow the [Definition of Done](../process/definition-of-done.md). Provide
the final revision, matching fixtures, images and stage receipts, timing and
memory results, fallback evidence and the status of human visual review.
