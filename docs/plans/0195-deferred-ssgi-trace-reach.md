# Plan 0195 — Deferred SSGI trace reach

- **Spec:** [Spec 0195](../specs/0195-deferred-ssgi-trace-reach.md)
- **ADR:** [ADR 0236](../adr/0236-deferred-ssgi-trace-reach.md)
- **Status:** Draft
- **Author:** Codex
- **Joint Human Review:** Pending for Spec 0195 and Plan 0195. ADR 0236 proposed.

## Objective

Test bounded continuation in the existing Windows Deferred trace and
composition passes and deliver it only if both indoor views benefit without
sacrificing near response, temporal stability or frame cost.

## Milestones / Task Breakdown

1. **Freeze the baseline.** On the merged design base, reproduce the
   [locked frames](../images/0195/README.md) with the recorded input
   hashes or document any drift and re-establish paired controls. Save
   the existing trace alpha, opaque HDR before and after GI, D32, final
   colour, camera, shaders, device, build and route evidence.
2. **Implement and test the bounded trial.** Preserve the short trace and
   distinguish range exhaustion from terminal failure. Use the existing
   Deferred shader variants. Add signed-confidence reconstruction with
   near priority. Compile, validate and run focused GPU controls before
   examining the four locked views.
3. **Check the measured benefit.** Use a fixed common configuration for all
   views. Start with one continuing direction per eligible half pixel,
   allowing a second within ADR 0236 if needed. Within each direction use
   eight evenly spaced forward probes from 1.5 to 6 m and reserve four for
   bracket refinement. Check 04 wall and 05 ceiling, near retention and
   exterior controls together. Preserve failed controls. If neither
   configuration satisfies the technical image criteria, report the
   failure and keep the existing product path. No timing of a failed
   candidate, wider limits or implicit threshold changes.
4. **Verify the final candidate.** Run the remaining checklist and the
   proposed paired timing, publish raw results and image comparisons for
   human review, and open the implementation PR with all applicable gates.

## Files / Modules Touched (expected)

| Scope | Files |
| --- | --- |
| Windows Deferred shader branches | `shaders/screen_space_diffuse_gi/ssgi_trace.slang`, `ssgi_compose.slang` and, for shared Deferred-only calculations, `ssgi_deferred_inputs.slang` in the same directory |
| Focused GPU fixtures | `tests/runtime/runtime_smoke_gpu_tests.cpp` |
| Verification | `docs/images/0195/implementation/` for measurements, views and reproduction notes |

Use existing dependencies, wrappers, shader validation contracts, graph,
runtime ABI and capture tools. Keep disposable analysis and capture files
outside the product. No product diagnostic flags.

## Sequencing & Dependencies

Require explicit joint human approval of Spec 0195 and Plan 0195, acceptance
of ADR 0236 and merge of this review before implementation. This proposal
defines a new measurement budget. Prior runs and their stop rules stay closed.

## Verification Checklist

- [ ] **R1, R3** — Build Release for Windows. Compare compiled Forward
  shaders, matched Forward controls and effective Deferred Off to the base.
  Reopen both indoor views, 02, and the delivered daytime corner and terrace.
  Exercise missing, restored and explicit Off, AO on both depth routes, TAA
  On/Off, an independent cold capture and resource refusal. Confirm routes
  and exact decoded RGB for Off. Compare GI shader outputs before TAA.
- [ ] **R2, R3** — Add GPU fixtures for matte donors just inside and beyond
  the near limit, at the outer limit, and behind thin, opaque, Mask and
  ineligible blockers. Include sky, silhouette gaps, odd extents, mirrors,
  pure emission and neighboring near and distant confidence. Count primary
  traversal, refinement and normal loads separately. Prove near HDR equality,
  absence of leakage and fallback on ambiguous hits. Check RenderDoc bindings,
  signed alpha, identical GBuffer/D32 and unchanged direct, specular, AO,
  fog, transparent and output paths. Validate all three Deferred SPIR-V
  variants, focused tests and applicable native, Vulkan, headless and image
  regression suites. Check resize, capture isolation, downgrade and recovery
  with clean Vulkan Validation Layers. Do not refresh goldens.
- [ ] **R3, R4** — Use matched pairs, never Unity textures as engine inputs.
  Confirm the actual 0171/0182 receiver and bright controls on their original
  fixtures. Report new accepted pixels, rejected crossings, On/Off luminance,
  coverage and full-frame MAE. Compare 02 and 04 slides, stops, donor exit,
  cuts and hold stability using [Spec 0182 R4](../specs/0182-windows-deferred-ssgi.md).
  Include an indoor move across the near boundary and screen edge. Check
  same-pose fallback with TAA disabled and hold-frame stability with it active.
  Submit stills and motion to a human, including row bands on the menu and wall.
- [ ] **R5** — Compare graph events and allocated bytes against base,
  including the existing 0182 limits. Report paired timestamps and formal
  performance-gate applicability and result separately.

## Proposed Windows performance protocol

Use the repository reference PC and quiet-window checks, RX 7900 XT,
1920 × 1080 Release Vulkan, mains power, FIFO 60 Hz, logical processor 7.
Freeze driver, fixture, camera and binaries. No validation, overlays,
RenderDoc, capture/readback or profiling layers during timing. Report
base and candidate hashes. Use the same timestamp boundaries on both.

Compare base SSGI On to candidate SSGI On for 02, 03, 04 and 05, with AO
and TAA active, Deferred effective, planar and DoF off. Per view run five
adjacent alternating pairs after one discarded 60 s session preheat on
02. Use 120 warm-up and 300 measured frames per run. Report all paired
differences of whole-frame p95, their median per view and separate trace
and composition costs. Budget **40 timed runs** plus one discarded preheat.
Stop this experiment at budget or the first invalid, refused or mismatched
run including preheat. Retain all data. Report a base-to-candidate delta
separately from earlier 0182 Off/On measurements.

Run the independent [performance contract](../process/performance-contract.md)
applicability check on the final diff and the formal Windows gate when selected.
Preserve JSON and exit status under the unchanged baseline and policy.

## Rollback Plan

Revert the Deferred shader branches and corresponding tests together.
No saved data migration or allocation change is involved.

## Definition of Done

Follow the [Definition of Done](../process/definition-of-done.md). Include
evidence for each requirement and unresolved items in the implementation PR.
