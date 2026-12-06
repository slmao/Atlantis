# Plan 0170 — Optional camera temporal antialiasing

- **Spec:** [Spec 0170](../specs/0170-camera-temporal-antialiasing.md)
- **Status:** Draft
- **Author:** Codex
- **Joint Human Review:** Pending review of Spec 0170, Plan 0170 and proposed ADR 0213

## Objective

Deliver the approved camera-only accumulation path without changing the Off
renderer. Use the scooter and terrace sequences to check temporal behavior,
resource use and regressions on Windows Vulkan.

## Milestones / Task Breakdown

1. Freeze the two camera rigs, their near-to-far/lens settings, exact per-frame
   poses, fixed AO Off/On variants and current image baselines from merged AO
   main. Add a deterministic private capture/test driver or reuse existing
   frame stepping. For the motion acceptance read the presented or resolved
   main frame in a persistent context. A succession of independent cold
   screenshots cannot measure temporal behavior. Keep the Unity references
   and the same geometry-anchored metrics linked from the implementation PR.
2. Add the camera enum through source/cooked compatibility, reflection and
   the regular Inspector. Verify edit, Apply, save/reopen and omission of Off.
3. Implement the approved sampled D32 and loaded read-only depth resource
   contract. Check one producer, persistent history imports, barriers and
   format/usage rejection with graph and Vulkan tests. Keep the regular D32
   allocation and descriptor path when Off.
4. Create history state and allocation under Runtime's context and retirement
   rules. Add deterministic jitter, matched AO projection, camera and content
   continuity checks and cold seeding. Test the CPU transforms and reset
   decisions before wiring the GPU resolve. Separate windowed, headless and
   independent capture ownership.
5. Integrate HDR reprojection and resolve, then the later blended composition
   before the existing post chain. Preserve the existing shadow and planar
   secondary-camera inputs. Establish depth/UV sign and output order in
   RenderDoc before tuning any constants. Keep shader controls internal.
6. Validate the final candidate against R1–R7. Preserve all raw exits,
   frame series, rejected runs, Vulkan logs, image sequences and memory logs.
   Open the implementation PR with links to the confirmed design approval
   and request actual maintainer visual review.

## Files / Modules Touched (expected)

- Asset System scene source, cooked camera compatibility and schema, World
  camera/instantiation and matching codec, authoring and Inspector tests.
  Use the existing reflective client and Editor UI unless tests identify a
  necessary shared authoring change to review.
- `src/runtime/src/runtime_application.cpp`, Runtime's private context and
  capture code, with focused runtime and headless fixtures.
- `src/renderer/src/renderer.cpp`, its renderer inputs and existing AO
  projection constants. A dedicated shader group for temporal resolve and
  composition with its approved shader build registration.
- `src/render_graph` executor and resource binding tests, `src/rhi` depth
  resource/command contracts, and `src/vulkan_backend` image usage, read-only
  attachment mapping and feature validation. No new backend.
- Existing managed conformance, image regression and performance entry points.

## Sequencing & Dependencies

Begin implementation only after explicit joint human approval and the
repository merge prerequisite for the design PR. Runtime history bookkeeping
follows the depth/graph contract. Freeze image and measurement inputs before
sampling a final candidate. Correctness and Vulkan checks precede the paired
GPU run. Use the repository's build and formal gate process. A confirmed
architectural deviation returns to review.

## Verification Checklist

- [ ] **R1.** Existing and explicit Off documents, enum rejection, cooked
  compatibility and managed conformance. Author through the Editor Inspector,
  Apply, save and reopen. Verify viewport setting follows the active camera.
- [ ] **R2/R3.** Math unit tests for jitter, identity/translation/rotation,
  UV signs, boundaries, depth reconstruction and disocclusion. Reset on all
  specified incompatible states. Headless tests for camera cut vs fresh seed,
  submit/failure continuity, deterministic still capture and independent history.
  In the window change from 03 to 02 and verify the first frame and history
  branch. Verify a moving draw invalidates the unsupported history.
- [ ] **R2/R7.** Vulkan windowed and headless clean, including two history
  indices, odd size, resize, Off/On, failure and independent capture. Inspect
  D32, current HDR, input/output history, sky rejection and blended composition
  in RenderDoc. Verify AO Off and On and coexistence with directional, point
  and planar rendering under the existing applicable combinations.
- [ ] **R4/R5.** Compare decoded pixels for legacy Off, explicit Off, restored
  Off and reopened Off in both locked fixtures and both delivered dayviews.
  Record the full 24 still, 48 motion and 24 hold frames for both modes and
  both shots after 16 warmup frames. Run the documented luma, edge, hold and
  cut checks. Include full frames and tracked crops for human visual review.
- [ ] **R6.** Apply the original Windows gate applicability and protocol to the
  final candidate. For enabled cost the proposed budget is one 60 s preheat,
  then exactly five alternating Off/On pairs per shot on RX 7900 XT. Each
  state uses 120 warmup and 300 measured frames at 1920×1080, fixed core and
  scripted camera motion. Stop at budget, environment refusal or invalid
  sample, retaining failures. Obtain approval for any replacement runs. Report
  individual pairs, paired frame p95 deltas, and resolve/composition timestamps.
  This enabled protocol is pending joint approval.
- [ ] **R7.** Measure additional successful device-local allocations in Off,
  steady On, capture with window present, and resize/retirement. Separate
  payload estimate from measured peak. Preserve the full system configuration.

## Rollback Plan

Turn the camera setting Off and save through the existing Editor. The default
parser path and legacy renderer remain available. Reverting a shipped schema
change requires resaving sources as Off before recooking with an older tool.

## Definition of Done

Follow the [repository definition](../process/definition-of-done.md). Satisfy
R1–R7 and attach the actual maintainer review and formal gate result.
