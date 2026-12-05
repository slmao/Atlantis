# Plan 0167 — Optional Directional Shadow Depth Offset

- **Spec:** [Spec 0167](../specs/0167-directional-shadow-depth-offset.md)
- **Status:** Approved
- **Author:** Codex
- **Joint Human Review:** Maintainer confirmed joint approval of Spec 0167 and Plan 0167 and authorized implementation on 2026-12-05. Design merged in [PR #499](https://github.com/slmao/Atlantis/pull/499).

## Objective

Carry the light-local value through existing scene authoring and into both consumers of the directional shadow projection. Demonstrate the recovered roof silhouette and default image equivalence.

## Milestones / Task Breakdown

1. Freeze the scooter source and captures from the projection replay and the two day delivery pairs. Record camera, exposure, sun, scene identity, full images and existing ROIs. Use disposable authoring copies. R3.
2. Add the light property, range and kind rules in the scene schema. Extend source/cooked reading and writing with zero-default compatibility, and project the value with the selected directional light. Verify existing Inspector and Apply/Save/reopen through the shared authoring flow. R1.
3. Extend the existing Runtime light-space calculation with the fixed-span translation in ADR-0210. Wire windowed and capture callers and verify matching constants for cast and sample. Keep the zero path and existing diagnostic behavior. R2.
4. Verify image, precision, authoring, Vulkan and applicable performance checks on the final Windows PC candidate. Provide the locked pairs and highlighted full-frame diffs for human review. R1–R3.

## Files / Modules Touched (expected)

| Area | Expected scope |
| --- | --- |
| Scene and authoring | `src/asset_system/` light semantic/data types, source/artifact codec, reflection and validation. Existing authoring tests and generated conformance inputs when those inputs cover the changed schema. Use the schema-driven Editor App Inspector and its property tests if presentation needs it. |
| Runtime | `src/runtime/include/atlantis/runtime/scene_extraction.h`, `src/runtime/src/scene_extraction.cpp`, `src/runtime/src/runtime_application.cpp`, `src/runtime/src/frame_capture.cpp`, and their existing applied-scene light selection and publication plumbing. |
| Verification | The existing Asset System, Authoring and Runtime tests and image/validation workflows. Verification fixtures and results live with the implementation PR. |

## Sequencing & Dependencies

Accept ADR-0210 and jointly approve this Plan and Spec 0167 in the design PR. Merge that PR before starting implementation. Establish a zero/default capture before comparing enabled images.

## Verification Checklist

- [ ] **R1, data and Editor.** Read legacy source and cooked light data. Round-trip default and nonzero values, check rejected negative, above-bound, non-finite and Point edits, and verify a kind change can clear the value atomically. Exercise Inspector Edit, Apply, Undo/Redo, Save and independent reopen. Confirm the existing light-selection behavior with multiple directional lights and with no effective directional light.
- [ ] **R2, projection.** Cover zero bit equality, in-range depth translation, unchanged X/Y and depth scale, near-caster inclusion and far-side exclusion. Compare caster and receiver matrices for the applicable selection. Exercise windowed, ordinary capture, headless and both sides of the directional comparison. Test no-shadow visibility independently of the offset.
- [ ] **R3, scooter.** Re-run the locked A/B, save/reopen and restore zero. Record pre-output HDR, D32, 7×7 center and bright paving, the 37×38 curb mask, the traced pixels and the full diff. Inspect the contact edge, the far-limit boundary and any unanticipated changed region. Obtain human image review.
- [ ] **R3, regression and Vulkan.** Compare the default street and terrace against the delivery at 1920×1061 and run the existing lighting goldens. Run the applicable Windows Vulkan Validation Layers checks on default, enabled and capture paths. Record resource and draw topology from runtime evidence.
- [ ] **R2, performance.** Run `atlantis_runtime --gate --applies` against the candidate diff and the applicable formal Windows gate with the committed baseline, tolerance, protocol and authorized budget. Record the raw outcome. This slice adds no new GPU work that requires a separate enabled sampling protocol.
- [ ] **PC scope.** Record Windows evidence. Android validation is outside the requested verification scope.

## Rollback Plan

Set the authored offset to zero and save to recover the existing visual treatment. Revert the implementation through normal review if needed. Keep the input scene snapshot so it can be restored on a build that predates the new property.

## Definition of Done

Follow the [repository definition of done](../process/definition-of-done.md), including approval, applicable gate evidence and human merge.
