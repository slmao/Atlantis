# Plan 0166 — Optional Camera Shadow Grading

- **Spec:** [Spec 0166](../specs/0166-camera-shadow-grading.md)
- **Status:** Approved
- **Author:** Codex
- **Joint Human Review:** Maintainer confirmed joint approval of Spec 0166, Plan 0166 and ADR 0209 and authorized implementation on 2026-12-05 after [PR #497](https://github.com/slmao/Atlantis/pull/497) merged as `3c760d95`. The maintainer limited timings to the formal Windows gate.

## Objective

Implement and verify the opt-in camera look on the existing SDR output path. Preserve original outputs for unconfigured cameras and verify the authored look survives a fresh Editor App launch.

## Milestones and expected scope

1. **Freeze the controls.** Keep the delivered day corner, terrace and scooter inputs. Use a disposable scooter scene copy, Release runtime, 691 × 343, original locked camera and +2.25 EV. Preserve Unity HDRP DX11 E36737 and Atlantis Vulkan E47359/E47374 as offline evidence. Record hashes, output target class, and paired baseline captures on the candidate's parent.
2. **Represent and persist the look (R1).** Update the existing camera scene type, grammar, semantic validation, cooked artifact codec, schema and scene-to-World instantiation in Asset System/World. Apply the established scene format versioning policy and check supported legacy input. Keep the new fields on the existing shared authoring transport and Inspector path. Regenerate affected reflection/SDK outputs and conformance vectors per the existing rules. In the Editor App, use the existing reflected enum/float and transaction model.
3. **Resolve output variants (R2–R3).** Add the per-view value to the existing Renderer input and forward the active camera look from Runtime, including ordinary standalone capture. Use the existing shader reflection/pipeline infrastructure for both graded output variants. Share their grading calculation. Keep the original Off variants and default capture path. Expected rendering scope is Renderer, Runtime camera extraction/output and frame capture, the output-transform shaders and their registered build/reflection fixtures. No new RHI or RenderGraph API.
4. **Verify (R1–R4).** Run the checklist. Compare numerical and visual results with the offline control before proposing an implementation PR. Record the approved sampling details in the review thread. Update as-built documentation with the implementation.

## Verification checklist

- [ ] **R1:** Test default and range/domain validation, malformed source/cook refusal, legacy camera without the group, round-trip save/reopen including disabled non-default values, and schema/version and generated binding conformance.
- [ ] **R1–R2:** In the Editor App, edit strength and limits on one camera, apply, switch to a second camera, save, completely reopen and recapture. Confirm scene camera ownership under viewport pose override and correct Off recovery after toggling. Include the isolated screenshot path and headless camera output.
- [ ] **R2–R3:** Test both existing SDR output target classes. Exercise black, both feather endpoints, representative ramps, zero strength, fog/Bloom order, Alpha, target recreation, and exact A/B/Off at a fixed extent. Check HDR and configuration matches before attributing LDR differences. Run focused unit/schema/cook/authoring/capture tests, headless/golden verification and Windows Vulkan Validation Layers. Keep existing baseline goldens unchanged unless individually reviewed under the normal policy.
- [ ] **R3:** Run the applicable formal Windows performance gate under the original repository baseline, budget and tolerance. Inspect one representative On/Off capture for equal pass/image topology and no additional image allocation. Measure paired enabled output-pass and frame GPU cost within a budget confirmed at joint review.
- [ ] **R4:** Use the locked scooter frame. Compare ΔE76 and mean decoded Y in road (117,275)–(124,282) and (102,258)–(139,296), menu (241,239)–(274,300), menu base (178,303)–(237,341) and awning (511,212)–(572,290). Protect the bright controls (471,140)–(478,147) and (129,322)–(136,329). Coordinates are top-left origin and exclude the lower-right edge. Review protected and intermediate-dark colors in the full image and crops with a maintainer. Compare the two delivered day views byte-for-byte in Off.
- [ ] **Review:** Confirm all gates and attach versioned results in the implementation PR. Reopen the Spec if the visual proof requires broader grading or lighting controls.

## Rollback and completion

Switch the scene camera Off to recover the stock output. Keep the proof scene disposable and leave the delivered scenes untouched. Use the repository [Definition of Done](../process/definition-of-done.md) for the implementation PR.
