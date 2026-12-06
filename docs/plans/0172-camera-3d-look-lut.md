# Plan 0172 — Optional camera 3D look LUT

- **Spec:** [Spec 0172](../specs/0172-camera-3d-look-lut.md)
- **Status:** Approved
- **Author:** Codex
- **Joint Human Review:** [PR #509](https://github.com/slmao/Atlantis/pull/509), 2026-12-06, approved the Spec and Plan together and authorized implementation.

## Objective

Deliver the SDR look table through both target classes of the existing output
pass. Preserve the legacy path, then verify both locked views and PC cost.

## Milestones / Task Breakdown

1. Freeze current main, the [study fixtures and LUTs](../images/0172/README.md),
   and the locked Off regression frames. Freeze the profile choice and CPU/GPU
   sampling protocol in joint review. Offline evidence has no timing claim.
2. Add strict `.cube` cooking and the versioned texture layout with catalog,
   artifact validation and round-trip tests. Reuse the sampled-float texture
   upload path. Exercise the two atlas reads against a CPU trilinear reference.
3. Add the scene and World camera fields, resolved Runtime reference, and the
   shared Editor Inspector Apply and Save path. Handle changes and dead asset
   references with existing authoring refusal and runtime lifetime semantics.
   Regenerate affected binding/conformance data using the repository tools.
4. Record enabled output variants with LUT-only and LUT plus shadow grade on
   sRGB and UNORM target paths. Keep the existing disabled shaders, shader
   bindings and graph shape. Verify an independent capture reuses the same
   immutable texture while its frame retains the needed resource.
5. Run R1–R4 verification on the frozen implementation revision, including
   human review of both sets of crops. Open the implementation PR, citing all
   raw receipts, scope adjustments and remaining failures if applicable.

## Files / Modules Touched (expected)

- Texture source cooker, texture layout/artifact/metadata and catalog dispatch
  in `src/asset_system` and `src/tools/asset_cooker`.
- Camera scene source/artifact/authoring schema in Asset System, World camera
  values and descriptor, scene instantiation, applicable generated SDK/codec
  vectors, and the Editor App Inspector and preset model.
- Runtime scene texture resolution, GPU realization and capture plumbing under
  `src/runtime`, the Renderer output contract and output shader variants under
  `src/renderer` and `shaders/output_transform_*`. Shader reflection table and
  build registrations only for the new contracts. Existing Vulkan sampled
  2D format support and RenderGraph upload work are reused.
- Focused asset/scene/codec, Editor, software LUT, real-Vulkan and image checks
  under `tests` plus the as-built architecture description.

## Sequencing & Dependencies

Start after joint approval, accepted ADR and design merge. Establish data
compatibility and lookup precision before Editor and full-frame validation.
No formal benchmark is part of the design PR. Diagnose unexpected failures
against the frozen candidate and ask once if a replacement sampling budget is
needed. Retain the original receipts.

## Verification Checklist

- [ ] **R1.** Identity/ramp/axis-marker cubes round-trip with red-fastest input
  and exact format/size. Refuse out-of-domain, mixed, broken, nonfinite and
  unresolved assets. Check old sources/artifacts, default omission, persistence,
  generated bindings and the real Editor inspector. Apply, save, reopen and
  capture with an overridden pose and the active camera settings.
- [ ] **R2.** Decode and compare main and candidate Off outputs at both locked
  test views and both already-delivered daytime views. Repeat for zero
  strength with a table assigned, restored/reopened Off, and shadow grading
  Off and On. Check capability fallback using a controlled failure of LUT
  realization on PC. Validate normal windowed, sRGB/UNORM,
  offscreen, screenshot, shell and background outputs. Keep Vulkan Validation
  Layers clean across asset selection, fallback and independent capture.
- [ ] **R3.** Run the six principal sample boxes, road coverage, dark flank and
  menu controls in the study. Compare GPU LUT at the same captured inputs with
  the offline candidate. Verify endpoints, identity and smooth ramps with no
  slice seams or double transfer. Review both full frames and local changes.
  Confirm linear half-float table and exact output-event bindings in RenderDoc.
- [ ] **R4.** Run `atlantis_runtime --gate --applies` and the unchanged Windows
  gate when selected. Proposed enabling-cost protocol for approval is one
  60 s preheat on the RX 7900 XT, five alternating Off/On pairs per locked
  view, 120 warm-up and 300 measured frames per state, same fixed core and
  1920×1080. Off and On keep the same exposure and shadow grade. Preserve
  raw output, paired and pass timings, and exit codes. Stop at the approved
  budget or first refused/invalid attempt. Observe device-local Vulkan image
  allocations and frees across enable, switch and independent capture with equal
  baseline render target settings, and report staging separately.

## Rollback Plan

Set strength to zero or clear the look asset, Apply and Save. Clear the asset
before resaving an On-authored scene for older builds.

## Definition of Done

Follow the [repository checklist](../process/definition-of-done.md). The
implementation PR records final judgment on R1–R4 and actual human review.
