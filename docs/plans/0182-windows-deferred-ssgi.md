# Plan 0182 — Windows Deferred with screen-space diffuse indirect lighting

- **Spec:** [Spec 0182](../specs/0182-windows-deferred-ssgi.md)
- **ADR:** [ADR 0229](../adr/0229-deferred-ssgi-inputs-and-lifetime.md)
- **Status:** Approved
- **Author:** Codex
- **Joint Human Review:** The maintainer confirmed joint approval of Spec 0182 and Plan 0182 and acceptance of ADR 0229 after [PR #529](https://github.com/slmao/Atlantis/pull/529) merged. The 2026-12-11 instruction authorizes Windows implementation, verification, one implementation PR, and the 40-run budget with the stated stop conditions.

## Objective

Deliver the SSGI portion of Plan 0175 Slice 3 for Windows. Demonstrate the
0171 effect on actual Deferred, including AO/TAA and resource refusal, with
capture isolation and pixel-exact Off behavior.

## Milestones / Task Breakdown

1. Freeze main after [PR #528](https://github.com/slmao/Atlantis/pull/528),
   current 0171 scene inputs, camera matrices and sample boxes. Record actual
   paths and the existing Forward SSGI output for the same settings.
2. Add the Deferred-only trace and composition inputs and shader validation.
   Share the diffuse terms with resolve. Wire opaque resolve, GI, TAA and
   Blend through the same RenderGraph and use the existing projection data.
3. Extend admission, lifetime accounting, effect state and isolated capture.
   Test GI-only decline, whole-route fallback, resize and recovery before taking
   the locked image evidence. Preserve authored controls and retry semantics.
4. Run the requirement checks, Vulkan validation and the bounded Windows
   sample on the final eligible candidate. Submit an implementation PR with
   raw receipts and a separate human image review status.

## Files / Modules Touched (expected)

| Owner | Expected scope |
| --- | --- |
| Renderer | `src/renderer/src/renderer.cpp` and the existing private Deferred frame input and resolve files in `src/renderer/src/`. Add only the optional borrowed bindings and graph passes. |
| Runtime | `src/runtime/src/deferred_frame.cpp`, `runtime_application.cpp`, `frame_capture.cpp` and `src/runtime/include/atlantis/runtime/runtime_application.h`. Own preparation, fallback, state and allocation receipts, including typed accounting for Forward SSGI scratch used by Deferred-requested fallback. |
| Shaders and shader validation | `shaders/deferred_opaque_probe/` and `shaders/screen_space_diffuse_gi/`. Share Deferred diffuse and current-frame GI math. Extend `src/runtime/deferred_frame_shaders.cmake` and `src/tools/shader_compiler/compile_and_validate.cpp` for the two new bindings contracts and AO compose variant. Preserve existing attachment and shader contracts. |
| Verification | Existing Runtime GPU and headless, Renderer, RenderGraph, shader-validation and image-regression tests. Reuse the 0171 scene and motion witnesses and the 0179 and 0180 depth, history and pressure controls. Record evidence in the implementation PR. |

## Sequencing & Dependencies

The maintainer must jointly approve Spec and Plan, accept ADR 0229 and merge
this design before implementation. Build on the existing Windows Deferred,
AO, TAA and DoF slices. Execute on Windows only. No new engine fields, scene
fixtures checked into production content, or changes to the permanent
performance baseline or gate policy are expected.

## Frozen fixtures

- **02 scooter and 04 bar.** Freeze 1920 × 1080 and the [02 registration](../images/0171/atlantis-02-settings.json)
  and [04 registration](../images/0171/atlantis-04-settings.json). The original
  04 has all four fills and no sky environment. Reuse the [0171 boxes and
  evidence](../images/0171/implementation/hdr-measurements-v4.json), the same
  camera/exposure and authored lights/materials in all arms. Protect the 02
  sunlit paving and 04 fill-lit wall. Freeze shared post, keep DoF Off and
  disable adaptive changes during comparisons. Hash the exact source scene,
  asset catalog, camera values and sampling regions. Compare within each path
  before comparing the effect between paths.
- **04 IBL coexistence control.** Use the registered 04 camera with the
  existing 0179 warehouse IBL and opaque AO fixture. Preserve and check the
  four fills, and keep the static contact patches absent as in that fixture.
  Use it when real AO in 04 is required. A requested AO flag on the original
  environment-free 04 remains a separate inactive-AO witness. Do not add fill
  or change exposure within a comparison. [0179 fixture evidence](../images/0179/README.md).
- **Geometry and pressure.** Reuse the 0171 lit matte donor, donor-exit and
  intervening blocker, and the 0179 main/filtered-depth, Mask and protected
  material witnesses. Use the existing 03 filtered pressure fixture only
  for memory/resize and isolated capture. Freeze the two already delivered
  full-frame daytime scenes for default Forward image regression.

## Verification Checklist

- [ ] **R1 · Actual route and authoring.** Record Runtime, Editor and headless
  route/effect dispositions. Apply, save and reopen the existing camera
  switch, select a camera with the opposite value under the same viewport
  pose override, and confirm the derived setting. Check explicit Forward,
  planar and SSGI + DoF leave the existing compatible route. Record any
  reduced or refused independent screenshot separately from the live route.
- [ ] **R2/R3 · Bindings and measurable picture.** Render Forward/Deferred ×
  SSGI Off/On on the original fixtures with AO/TAA Off. Compare opaque HDR at
  equivalent boundaries. Record GBuffer class, main D32, visibility where
  active, donor HDR, trace confidence, correction/compose and post colour.
  Identify event numbers, formats and sampled resources. On the 04 IBL
  witness inspect material AO and screen visibility separately. Exercise a
  black-base emissive, pure mirror, sky, passthrough, alpha just under/equal/
  over cutoff, blocked donor and lower-than-fallback IBL case. Verify the
  normal-mapped lighting normal and geometric rejection are used in their
  intended stages. Check a Blend overlap against opaque depth and a no-Blend
  fixture. Apply R3 to the [frozen sample boxes](../images/0171/implementation/hdr-measurements-v4.json)
  and compare the signed effect to current Forward. Keep remaining scene and
  reference differences distinct from effect behavior.
- [ ] **R4 · Motion and history.** Reuse the 0171 02/04 tracks after 16 warm-up
  frames, with 24 held, 48 slide and 24 settled frames. Use the separately
  recorded wider donor exit, with a same-pose GI-Off fallback control. Check
  with and without TAA. Use actual AO with the 04 IBL control. Verify one
  camera cut and effective route/AO/GI transitions against cold frames.
  Trace both existing AO depth modes, compare matched temporal phase and
  show that TAA uses the compose output while tracing consumes only raw
  current resolve RGB. Assess the R4 thresholds and obtain human review of
  donor fade, trails and edge flicker.
- [ ] **R5/R8 · Failure, isolation and allocations.** Inject one partial GI
  image failure and one affected pipeline/binding failure. Verify a
  same-input Deferred Off fallback, retained AO/TAA, release receipts and
  cold reentry. Exercise the existing whole-route fallback separately.
  Stress the 1080p filtered AO/TAA case and both-depth overlap, odd resize,
  shrink and teardown. At reduced live extent request a different-size cold
  screenshot and compare next-frame history index, history hashes, depth and
  RGB against a no-capture arm. Repeat with refused scratch and under 1080p
  pressure. Log all real allocations, both depth owners, any replacements,
  the steady/peak totals, and host readback separately.
- [ ] **R6 · Off.** Compare main and candidate at the same actual path and
  phase. Check absent, explicit, zero-work and restored/reopened Off on
  both shots, plus the two delivered daytime views on default Forward. Use
  live Deferred output if a 1080p independent screenshot falls to Forward.
  Compare representative D32 and HDR and the existing Forward SSGI On
  control to catch changes in shared shader paths.
- [ ] **R7/R8 · Build and final gates.** Run affected native, shader, image and
  Windows Vulkan Validation Layers tests. Include resize, masks, fallback,
  independent capture and headless. Complete technical image and Vulkan
  preflight before performance sampling. Record the formal-gate applicability
  and outcome separately. Link the actual human decision in the implementation PR.

## Proposed Windows performance protocol

Use the Windows RX 7900 XT reference PC, Release Vulkan timestamps, mains
power, FIFO 60 Hz, logical processor 7 and the repository quiet-window checks.
Freeze driver, display, executable, shaders and fixture inputs. Disable
validation, RenderDoc, readback, overlays and Tracy during timing. Use the
same candidate build and no new culling or submission change between arms.

Discard one 60 s preheat on 02 with AO, TAA and SSGI Off. Measure the following
four groups at 1920 × 1080. For each, run five adjacent SSGI Off/On pairs,
alternating direction by pair, with 120 warm-up and 300 measured frames per
run. DoF and planar are Off throughout. Verify actual Deferred and every
requested effect in preflight and each run.

| Group | Locked camera and scene | AO/TAA |
| --- | --- | --- |
| 1 | 02, original 0171 outdoor fixture | Both Off |
| 2 | 02, same fixture | Both active |
| 3 | 04, original 0171 direct-only bar with four fills | Both Off |
| 4 | 04, the frozen 0179 IBL bar with the same camera and four fills | Both active |

The two 04 groups answer separate SSGI questions. Compare Off and On only
within each group. The budget is **40 timed runs** plus the discarded preheat.
Stop at budget or the first invalid, mismatched or refused run, including
preheat. Retain the raw series, exits and any incomplete pair. Missing
prerequisites stop affected sampling; a valid overrun is retained as measured.
Extra or replacement sampling requires independent approval.

Compare the median of five within-pair whole-frame `gpu_span_ms` p95 deltas
against +2.50 ms in each group. Report opaque lighting, trace, composition,
AO/TAA and Blend separately, keeping nested intervals out of totals. The prior
Forward cost includes SSGI-specific draw-count changes. Use it as historical
context only. After `atlantis_runtime --gate --applies`, run one independent
`atlantis_runtime --gate --json` where applicable on the final candidate, with
the unchanged repository baseline, tolerance and policy. Preserve the actual
JSON and exit code. [Performance contract](../process/performance-contract.md).

## Rollback Plan

Revert this integration to restore the previous `effect-ssgi` Forward routing.
Existing source and cooked scenes retain their 0171 camera setting.

## Definition of Done

Follow the [Definition of Done](../process/definition-of-done.md). Include a
versioned image and allocation record, confirmed Windows results and a separate
maintainer image decision in the implementation PR.
