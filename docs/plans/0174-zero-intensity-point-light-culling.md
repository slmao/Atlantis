# Plan 0174 — Zero-intensity point-light culling

- **Spec:** [Spec 0174](../specs/0174-zero-intensity-point-light-culling.md)
- **Status:** Approved
- **Author:** Codex
- **Joint Human Review:** Maintainer, 2026-12-08, [PR #513](https://github.com/slmao/Atlantis/pull/513) merged. The maintainer explicitly approved Spec 0174 with Plan 0174 and ADR 0217 and authorized implementation in the follow-up request.

## Objective

Apply the eligibility rule in ADR 0217 and verify visual equivalence and
end-to-end cost on the Windows reference PC.

## Milestones / Task Breakdown

1. Freeze the paired base and fixture inputs. Preserve the locked 1920×1080
   scooter (26° vertical FOV) and bar (46°) projections, the 59 authored zero
   lights and the four capture fills, with existing material, lighting,
   exposure and shadow settings. Save baseline screenshot and runtime state.
2. Add the exact-zero check in Runtime's current spatial mask builder. Add
   focused eligibility coverage for mixed lights spanning both mask words,
   changing intensity from zero to positive and back, and the all-lights
   reference. Keep existing active-light and fallback tests meaningful.
3. Run final Windows verification below. Submit implementation PR with the
   accepted design links, build and test receipts, matched image pairs and GPU
   results. Record any requested human image review after feedback arrives.

## Files / Modules Touched (expected)

- `src/runtime/src/scene_extraction.cpp` and the mask-builder contract comment
  in `src/runtime/include/atlantis/runtime/scene_extraction.h`.
- `tests/runtime/point_light_rejection_equivalence_tests.cpp`, extending the
  existing conservative-association and mask transcriptions as required.
- `tests/runtime/pbr_render_gpu_tests.cpp` for the mixed receiver case if the
  existing harness can express it. Use existing captures for Bistro fixtures.

## Sequencing & Dependencies

Start implementation after the joint review, ADR acceptance and design merge.
The current production list and test-only controls supply the reference.

## Verification Checklist

- [ ] **R1.** Confirm signed zero and positive near-zero values, positive
  lights in both mask words, retained indices, and that changing intensity
  restores the exact old contribution on the next applied frame. Run the
  focused Runtime extraction, point-light equivalence and PBR GPU tests.
- [ ] **R2.** On scooter and bar, compare matched locked frames and the same
  deterministic lateral sequence from the old and new path. Include pixels
  around glass/Blend geometry and the lit floor or paving. In a separate
  mixed-light fixture, show the contributor at its finite-range boundary and
  light a Blend receiver. Edit from zero to positive and back. Verify an
  intervening zero-intensity slot leaves a later active point shadow selection
  intact. Save decoded pixel differences and capture/repro settings. Run the
  existing headless image regressions with Vulkan Validation Layers clean on
  applicable windowed and independent capture paths.
- [ ] **R3.** Proposed paired budget for review is one 60 s Windows GPU
  preheat, then five alternating baseline/candidate pairs per locked fixture
  on the RX 7900 XT and the repository's fixed core. Each run discards 120
  frames and measures 300. Freeze build config and asset content, retain each
  sample and stop at budget or first invalid/refused run. Record each pair,
  whole-frame `gpu_busy_ms` p95 and `gpu_span_ms` check, `Opaque` and
  `Transparent` GPU regions, `ClusterBuild` CPU and CPU active p95. The
  repository metric counts the outermost GPU regions. Use the sub-pass times
  separately. Query `--gate --applies`, run the formal Windows `--gate --json`
  when selected, and preserve the baseline, tolerances, raw result and exit.
- [ ] **R4.** Compare descriptor and uniform write counts at equal scene
  inputs. Confirm the Renderer pass and allocation sets at equal extents via
  existing profiler/allocator evidence, including standalone capture. Record
  the zero incremental GPU allocation and confirm the supported file/schema
  and validation state in the implementation PR.

## Rollback Plan

Revert the eligibility predicate and its focused assertions. The same scene
source, cooked assets and uniform layout work on either build.

## Definition of Done

Follow the [repository checklist](../process/definition-of-done.md). The
implementation PR links R1–R4, retained gate/visual evidence and actual human
review status.
