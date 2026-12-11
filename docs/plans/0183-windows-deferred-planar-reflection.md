# Plan 0183 — Windows Deferred with single-pane planar reflection

- **Spec:** [Spec 0183](../specs/0183-windows-deferred-planar-reflection.md)
- **ADR:** [ADR 0230](../adr/0230-deferred-planar-reflection-continuation.md)
- **Status:** Approved
- **Author:** Codex
- **Joint Human Review:** Maintainer approval of Spec 0183 and Plan 0183, acceptance of ADR 0230 and merge of [PR #531](https://github.com/slmao/Atlantis/pull/531) were confirmed on 2026-12-11. The instruction authorizes Windows implementation and verification, a 40-run paired budget under this plan, and an implementation PR.

## Objective

Deliver the planar reflection portion of Plan 0175 Slice 3 on Windows.
Verify the existing terrace glass optics and ordinary fallback while the
eligible primary view remains Deferred.

## Milestones / Task Breakdown

1. Freeze the delivered terrace with and without its marker, the two poses,
   the street corner Off regression and the pre-change actual paths. Record
   camera matrices, sample boxes and exact content hashes. Reuse the Spec 0165
   synthetic clip and projection witness.
2. Declare the existing Forward mirror HDR dependency on Deferred Blend.
   Preserve reflected Forward donors, the single marked draw, main depth and
   ordinary transparent sorting. Demonstrate the live frame without effects.
3. Admit mirror resources independently for live and cold screenshot views.
   Charge and retire images and camera buffers with the current Deferred
   ledger, preserve existing primary fallbacks and isolate optional failures.
4. Verify picture, persistence, ordering with other effects, Vulkan,
   recovery, screenshot isolation and Off regressions. Time the final eligible
   candidate within the approved budget and submit a Windows implementation PR.

## Files / Modules Touched (expected)

| Owner | Expected scope |
| --- | --- |
| Renderer | `src/renderer/src/renderer.cpp` for pass dependency, donor variant invariants and the existing Blend draw continuation. |
| Runtime | `src/runtime/src/deferred_frame.cpp`, `src/runtime/src/runtime_application.cpp`, `src/runtime/src/frame_capture.cpp` and `src/runtime/include/atlantis/runtime/runtime_application.h` for route admission, planar preparation, typed allocation ownership, fallback and independent capture. |
| Verification | Reuse `tests/runtime/pbr_render_gpu_tests.cpp`, `tests/runtime/scene_reload_gpu_tests.cpp`, `tests/runtime/runtime_control_tests.cpp`, existing reflection and Deferred GPU/headless witnesses, and the RenderGraph retention, attachment-load and texture sampling suites. Use existing Runtime profiling and capture evidence paths. Extend affected tests where needed to prove the approved cases. |

## Sequencing & Dependencies

Start implementation from main containing the jointly approved Spec 0183,
Plan 0183 and accepted ADR 0230. Reuse [Spec 0165](../specs/0165-single-pane-planar-reflection.md)
and the Windows Deferred sequence through [Spec 0182](../specs/0182-windows-deferred-ssgi.md).
No scene/protocol/SDK field, shader asset, RHI change or permanent performance
baseline change is planned. Reuse accepted RenderGraph and capture entry points.

## Frozen fixtures

- **Terrace.** 1920 × 1061, EV +2.10, vertical FOV 0.676 rad, near 0.045 m,
  far 200 m. Locked position `(6.9179976, 1.3620000, 4.3198054)`. Shifted
  position `(7.0851988, 1.3605007, 4.1339520)` is +0.25 m along the saved
  camera-right axis at the same orientation. Use the original delivered
  world matrices for both poses. Retain the delivered right-window split and
  pane material, daylight, environment, exposure and disabled fog/Bloom.
  Freeze TAA phase where enabled. Freeze all asset and camera inputs and
  vary only the declared switches within each comparison.
  [Fixtures and 0165 registration](../images/0165/README.md)
  · [Ray and image evidence](../images/0165/verification.md).
- **Receiver evidence.** Freeze the facade probes at (1870,395) and
  (1748,394), and the upper awning probes at (1855,340) and (1734,339),
  respectively locked and shifted. These are per-pose rays. Use a tracked
  architectural feature and the analytic projection control for displacement.
  Record pixels, HDR and aperture coordinates for the corresponding pane
  and nearby non-receiver. Review the right-window crop for the arch,
  awning, curtains and furniture against the delivered Forward comparison.
- **Controls.** Use the existing synthetic reflection witness for a known
  reflected position, retained-plane clip, a foreground depth overlap and
  an unmarked object sharing the Blend material. Use the two delivered
  daytime cameras for default Forward regression. For effects pressure use
  the same terrace IBL and fixed AO/TAA/SSGI settings, and a separate
  AO/TAA/DoF configuration. Exercise both AO depth modes, including
  filtered depth, with the existing mixed-material witness when necessary.

## Verification Checklist

- [ ] **R1/R3 · Actual paths and picture.** Take Forward/Deferred × planar
  Off/On at each terrace pose as live frames, with other screen effects Off.
  Save two four-way full-frame and window comparisons. Record Runtime
  actual path and independent planar outcome, and identify resource events
  in the native Vulkan captures. Apply the R3 comparisons to raw mirror
  HDR and D32, projection and aperture, main pre/post-Blend HDR and decoded
  display RGB. Count changed pixels outside the receiver coverage. Measure
  the synthetic projection error and verify pane alpha and unchanged
  shared-material glass. Obtain human review of parallax, awning and
  interior visibility. Record remaining awning geometry differences separately.
- [ ] **R2/R4 · Attachment bindings, order and history.** In RenderDoc
  identify primary `OpaqueRecords`, main D32, resolve and the opaque-effect
  chain, mirror Forward Opaque/Mask draws, private RGBA16F/D32, and the
  marked draw in `DeferredBlend`. Record the actual reflected texture
  sampled at that draw and Blend depth state, opaque foreground rejection,
  one receiver draw, and the subsequent main post. Check AO/TAA/SSGI and
  AO/TAA/DoF on actual Deferred with the pane present, including
  main versus filtered AO depth. Verify jitter compensation over
  a slide and settled frames. At matched phases compare opaque HDR/D32,
  TAA source/destination hashes and temporal index with the mirror Off
  or declined, including pane exit and reentry without a camera cut.
  Verify cuts still reset. Check the existing unrelated SSGI + DoF refusal.
- [ ] **R1/R5/R6 · Persistence, Off, failure and isolation.** Set the pane
  through the existing Editor authoring entry, Apply, save, reopen,
  restore Off, and repeat at the saved terrace poses. Compare settled
  same-path Off with pre-change main and the two delivered default-Forward
  PNGs, and record representative opaque HDR/D32. In a matching scripted
  camera sequence force aperture rejection, a partial mirror allocation
  failure after the color target, and a variant preparation refusal.
  Require precise reasons, immediate ordinary glass, safe cleanup, same
  Deferred main output and temporal phase as a matched no-reflection
  control, and recovery when the cause clears. Exercise mandatory route
  fallback separately. Request a successful cold independent screenshot
  with its own planar bindings on an admitted smaller live extent.
  Repeat under pressure and with forced screenshot refusal. Compare the
  next live route, history hashes and pixels to a no-request sequence.
- [ ] **R8 · Memory and Vulkan.** Measure committed and released padded bytes
  when toggling, exiting the aperture, resizing to an odd extent, saving
  and reopening, taking the whole-route fallback and capturing
  independently. Record each mirror attachment and camera buffer,
  retained main and filtered depth, motion history and either DoF or SSGI,
  any replacement overlap, and peak before and after retirement. Record
  isolated capture, device-local/host-visible classification where known,
  and host readback separately. Apply the proposed per-context and joint
  ceilings. Run affected build, native, headless and image checks, and run
  Vulkan Validation Layers on live, capture, refusal/recovery and held/slide
  paths. Keep the raw validation output.
- [ ] **R7 · Timing and formal gate.** Complete technical image and Vulkan
  preflight before timing. Report all raw timings, path/effect receipts,
  reasoned incomplete runs and the separate official gate outcome.
  Link the actual human visual decision when given.

## Proposed Windows performance protocol

Use the Windows RX 7900 XT reference PC with Release Vulkan profiling,
FIFO 60 Hz, logical processor 7, mains power and the repository quiet-window
checks. Freeze executable, shaders, driver, assets and display. Record
timestamps without RenderDoc, Vulkan Validation Layers, readback, overlays
or Tracy. Use identical builds, EV +2.10 and 1920 × 1061 in every group.
Only the pane mark varies within a pair. Use one discarded 60 s preheat at
the locked pose with Deferred and optional effects Off.

| Group | Pose | Fixed opaque effects |
| --- | --- | --- |
| 1 | Locked | AO/TAA/SSGI/DoF Off |
| 2 | +0.25 m camera right | AO/TAA/SSGI/DoF Off |
| 3 | Locked | AO/TAA/SSGI active, DoF Off |
| 4 | +0.25 m camera right | AO/TAA/SSGI active, DoF Off |

Run five adjacent planar Off/On pairs per group, alternating order by pair.
Each run uses 120 warm-up and 300 measured frames. Verify actual Deferred,
active fixed effects and actual planar disposition as preflight and per-run
checks. DoF coexistence is verified in images, ordering and memory without
using this timing budget.

Stop after **40 timed runs** or at the first invalid, mismatched or refused
run, including preheat. Preserve raw samples, exits and any incomplete pair.
A valid overrun counts toward the budget and is retained. Extra and
replacement sampling requires independent approval. For each group compare
the median of the five within-pair whole-frame `gpu_span_ms` p95 increments
with the proposed **+2.00 ms** bound. Report mirror pass, Blend, opaque
stages, reflected draw count and triangles separately and avoid adding
nested timers. The old Forward paired medians of +1.31 and +1.55 ms provide
budget context only. [Spec 0165 raw timing](../images/0165/paired-windows-off-fix.json).

On the final candidate run `atlantis_runtime --gate --applies`. If selected,
run the independently applicable `atlantis_runtime --gate --json` under the
unmodified Windows protocol, baseline and tolerance. Retain raw JSON,
the exit code and verdict, with any refusal or failure.
[Performance contract](../process/performance-contract.md).

## Rollback Plan

Revert the Deferred integration to restore the prior `effect-planar` route
choice. Existing marked scenes and their ordinary and reflected Forward
behavior remain usable.

## Definition of Done

Follow the [Definition of Done](../process/definition-of-done.md). Provide
versioned image, event, Vulkan, fallback and allocation evidence, confirm
the timing result and track maintainer visual review separately in the
implementation PR.
