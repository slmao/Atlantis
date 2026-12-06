# Plan 0171 — Optional screen-space diffuse indirect lighting

- **Spec:** [Spec 0171](../specs/0171-screen-space-diffuse-gi.md)
- **Status:** Approved
- **Author:** Codex
- **Joint Human Review:** [PR #507](https://github.com/slmao/Atlantis/pull/507), 2026-12-06, approved Spec 0171 and Plan 0171 together and authorized implementation, including the proposed PC sampling budget.

## Objective

Deliver forward SSGI behind one camera preference and keep the existing Off path
identical. Verify both locked Bistro fixtures and separate geometry-controlled
bounce cases, then report Windows image quality, frame cost and allocation.

## Milestones / Task Breakdown

1. Freeze [02 and 04 settings, source digests and baseline frames](../images/0171/README.md).
   Save the reference receiver and direct-light boxes plus registration on each
   Atlantis view. Use the existing disposable fixtures and one tiny donor/wall
   control with no baked data. Record otherwise equivalent static captures and
   one cut/slide schedule before tuning constants.
2. Add the reflected camera enum, lossless source/cooked compatibility, World
   instantiation and existing Inspector flow. Regenerate native/managed schema
   conformance data through the approved generator.
3. Add the ordered HDR colour binding contract, Vulkan validation and graph
   tests. Prove three matching attachments and read transitions in a small
   fixture first. Add Runtime's optional per-context resources with the existing
   depth selection, eligibility and safe retirement rules.
4. Add SSGI opaque output variants for the supported materials, masks for
   ineligible winners, then half-resolution trace and full-resolution
   composition. Hook the same colour chain into windowed and headless rendering,
   and verify AO, TAA, directional/point shadows and planar receiver ordering.
5. Verify R1–R7 on the frozen final revision, then open a review-ready
   implementation PR with images, tracked sequence, capture coordinates,
   RenderDoc events and raw measurement receipts. Request actual visual review.

## Files / Modules Touched (expected)

- Camera scene grammar, cooked artifact schema, World descriptor, authoring and
  conformance surfaces in `src/asset_system`, `src/world`, `src/authoring`,
  `src/editor_app`, applicable SDK-generated bindings and their tests.
- Renderer private inputs and `src/renderer/src/renderer.cpp`, shader build
  registration, enabled opaque material shader variants and the dedicated
  SSGI shader group. Preserve existing ordinary variants.
- `src/runtime/src/runtime_application.cpp`, private Runtime frame/capture
  ownership and existing pipeline realization. Enumerate runFrame changes in
  the implementation PR. `src/rhi`, `src/render_graph` and `src/vulkan_backend`
  only as needed for ADR 0214's attachment and execution contract.
- Relevant native, GPU, scene and Editor checks under `tests/` and
  `src/editor_app/tests`, and the resulting as-built architecture description.

## Sequencing & Dependencies

Start implementation after explicit joint approval, Accepted ADR and design
merge. Use merged AO/TAA main as the baseline and preserve unchanged evidence
with source/input receipts. Keep geometry evidence and Vulkan validation ahead
of formal sampling. Obtain review for any further architectural change.

## Verification Checklist

- [ ] **R1.** Exercise absent/explicit Off, invalid enum, old cooked fixtures,
  C++ and C# codec vectors, Inspector edit, Apply and save/reopen. Check which
  camera owns the switch when the viewport pose is overridden.
- [ ] **R2/R3.** Test depth reconstruction, one-sided normal and confidence
  math, donor rejection, exact zero-confidence fallback, disabled and
  allocation-failure branches. Verify one producer per image, ordinary
  one-colour/depth-only operation and mismatched format/count/extent/binding
  rejection. In RenderDoc read the opaque HDR, both outputs, depth, trace,
  composition and first downstream TAA/output event. Verify an occluding
  ineligible draw clears older receiver information and specular/direct terms
  are untouched in the controlled fixture.
- [ ] **R4/R5.** At 1920×1080 repeat locked 02 and 04 with fixed camera, lighting,
  exposure and materials, AO Off/TAA Off initially. Retain the four fills in
  04 and the sample boxes in the evidence. Use 16 warm-up frames, then
  24 static, 48 lateral and 24 held frames. Same pose route for On/Off per view.
  Use 0.22 Unity m camera-right displacement scaled per registration. On a
  wider separate route show a named donor leave the screen while the receiver
  remains measurable. Run the synthetic blocker and legacy-IBL fixture.
  Repeat motion with TAA On and test the 04→02 cut against an independent cold
  seed. Repeat locked Off baselines with AO and TAA On at identical frame index.
  Reopen and repeat both locked Off captures and compare the two delivered
  default-Off daytime views. Obtain maintainer feedback on registered frame
  crops, donor exit, bright controls and the first eight held frames.
- [ ] **R2/R7.** Run Vulkan Validation Layers with windowed, headless, AO/TAA
  Off and On, loaded read-only D32 with transparent/planar receiver, directional
  and one local point shadow, odd dimensions, resize and failure injection.
  Verify allocation/retirement using actual successful Vulkan device-local
  allocation sizes for Off, steady On and peak while a same-size independent
  capture and resize coexist. Capture the peak timeline with actual frees.
- [ ] **R6.** Apply `atlantis_runtime --gate --applies` to the final revision
  and run `atlantis_runtime --gate --json` when selected. Preserve the formal
  baseline, policy, raw result and exit code. The proposed enabling-cost budget
  subject to review is one 60 s preheat on the RX 7900 XT, then five alternating
  Off/On pairs per locked shot on the same fixed core, with 120 warm-up and 300
  sample frames per state at 1920×1080. Use the locked trajectory with AO and TAA
  Off for these pairs. Report matching full-frame p95 deltas and per-stage GPU
  timestamps, including the cost change in the opaque pass. Keep combined
  timestamps separate from affected subpasses. Stop at the budget, or at a
  refused or invalid attempt and retain every raw receipt. Any replacement
  sampling requires approval under the repository's measurement rules.

## Rollback Plan

Turn the camera option Off and save. Keep the existing scene and renderer path
available. Save On-authored input back to Off before older binaries recook it.

## Definition of Done

Follow the [repository checklist](../process/definition-of-done.md). Attach
R1–R7 evidence and maintainer visual judgement in the implementation PR.
