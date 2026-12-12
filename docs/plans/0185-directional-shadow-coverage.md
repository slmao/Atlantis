# Plan 0185 — Directional shadow coverage

- **Spec:** [Spec 0185](../specs/0185-directional-shadow-coverage.md)
- **Status:** Approved (effective on merge)
- **Author:** Codex
- **Joint Human Review:** On 2026-12-12 the Atlantis maintainer jointly approved Spec 0185 and Plan 0185 and authorized implementation through verification and a review-ready PR after [PR #534](https://github.com/slmao/Atlantis/pull/534) merges.
- **Decision:** [ADR 0231](../adr/0231-authored-directional-shadow-coverage.md), Accepted

## Objective

Expose the existing single-map projection controls consistently and verify
which surfaces gain or lose shadow coverage with the edited light.

## Milestones / Task Breakdown

1. **R3, R4.** Freeze disposable copies of the registered Bistro Unity
   exterior, three cameras and Unity HDRP DX11 NoDOF inputs. Record source,
   runtime, shader and capture identities. Reproduce the original projection
   before evaluating the candidate.
2. **R1.** Implement the light value, reflected defaults, bounds, validation
   and versioned data from ADR 0231. Update cooker and loader admission.
   Exercise Inspector changes through the normal authoring path.
3. **R2.** Propagate the applied values through World and the existing
   directional selection into the shared Runtime projection. Include width
   in effective temporal content changes. Exercise viewport and capture paths.
4. **R3, R4.** Verify the final build and paired images. Supply the actual
   evidence and review decisions in the implementation PR.

## Files / Modules Touched (expected)

| Area | Scope |
|---|---|
| Asset System | Under `src/asset_system/`, scene types, validated data, semantic types/schema, reflected asset schema, authoring mapping, scene source/artifact headers and codecs, cook and decode. Update the existing scene schema admission in `src/tools/asset_cooker/cook_command.cpp` and `src/runtime/src/scene_load.cpp`. |
| Authoring and World | `src/authoring/src/document_validation.cpp`, World light value and `src/world/src/scene_instantiation.cpp`. |
| Editor App | `src/editor_app/Atlantis.Editor.Model/SceneObjectPresets.cs` and the existing Inspector field presentation in `src/editor_app/Atlantis.Editor/MainWindow.cs`. Use the shared schema. |
| Runtime | `src/runtime/include/atlantis/runtime/scene_extraction.h`, `src/runtime/src/{scene_extraction,runtime_application,frame_capture}.cpp` and existing declarations for these projection consumers. Preserve source compatibility of default callers. |
| Verification | Existing tests in `tests/{asset_system,authoring,world,runtime}`, Editor App scene-object tests and affected generated C# conformance vectors. Regenerate through existing tooling. Keep external scene copies and captures local. |

## Sequencing & Dependencies

Obtain explicit joint approval for this Spec and Plan and acceptance of
ADR 0231. Merge the design before implementation. Use the same candidate
binary and shader set across comparison runs. No new tool dependency,
build target, renderer path or shader change is planned.

## Verification Checklist

- [ ] **R1.** Test old source and cooked data, strict old-version rejection,
  minimum writer versions, each extended value alone and together, mixed
  camera groups including DoF and LUT, invalid flags, truncated records,
  duplicates, nonfinite values, exact endpoints, Point and atomic kind changes.
  Check authoring round trips, schema conformance, creation defaults, Apply,
  undo/redo, save and independent Editor reopen.
- [ ] **R2.** Check the previous 16 m matrices bitwise at zero and legacy
  offsets. Test each axis, independent depth translation, default selection
  with no sun, multiple directional lights, far-plane loss and temporal
  resets. Inspect matching cast/sample matrices on windowed Forward and
  Deferred, reflected views, headless and ordinary captures. Run both sides
  of the existing shadow diagnostic and verify the control omits casters.
- [ ] **R3.** Use registered 01 corner, 02 scooter, 03 terrace at vertical
  FOV 37°, 26°, 38° respectively, +2.10 EV, sun forward
  (0.195366, −0.920505, 0.338383), intensity 7.7, color (1, 0.94, 0.85).
  Keep AO, TAA, SSGI and DoF off on Atlantis. Compare original and edited
  projections, then shift each camera right 0.25 m without rotating it.
  At 02 inspect (210,721) and (400,733) and their reprojections near
  (160,721) and (346,733). Record map UV, caster depth, receiver depth,
  shadow toggle and Resolve HDR. Check paint [1655,1701) × [801,832),
  sunny paving [126,170) × [862,885) and menu [608,683) × [600,721).
- [ ] **R3.** Freeze common ground support before comparing either candidate.
  Use top-left, half-open rectangles 01 (285,792)–(943,1040),
  02 (0,625)–(528,965), 03 (2,800)–(1550,1040). Match linear depth after
  jitter correction within 0.5%, remove depth breaks and their immediate
  neighbors, require agreeing normals within 10° and both world Y components
  above 0.8. Compare blocked sets against single-tap Unity cascade depth
  using the bound transforms, normal offset and reversed Z. Count out-of-map
  Atlantis samples as lit. Report IoU and nearest edge distances including
  missing edges. Reproject the same surface samples for the shifted views.
  Review full-frame and enlarged evidence including far-side losses and fine
  edges. A replay override cannot substitute for final build evidence.
- [ ] **R4.** Reset and reopen, compare original output pixel by pixel,
  verify the Spec 0167 legacy offset case and default daytime corner and
  terrace. Run relevant unit, integration, image and headless checks under
  the [testing strategy](../process/testing-strategy.md). Run applicable
  Windows and Android build and Vulkan validation checks per the
  [Definition of Done](../process/definition-of-done.md). Identify the
  Android device and any outstanding device checks explicitly.
- [ ] **R2, R4.** Verify the same map allocation, pass and draw topology.
  Record timing and the independent formal Windows verdict below. Include
  the human visual review outcome separately.

### Proposed measurement budget

After technical image and Vulkan preflight, use a Windows RX 7900 XT at
1920 × 1080 on 02 and 03 with the verified Deferred path. Alternate order
for five matched original/edited pairs per camera, 120 warm-up frames and
300 measured frames per run. Report the shadow interval if already exposed
and median paired whole-frame GPU p95 change per camera. Propose +0.50 ms
per camera as a review bound for extra rasterization. Stop at 20 timed runs
or the first invalid, mismatched or refused run including preheat. Preserve
all attempts and incomplete pairs. Additional sampling requires approval.

Separately run `atlantis_runtime --gate --applies` on the final diff and
execute the selected [Windows gate](../process/performance-contract.md)
with the existing protocol, baseline and tolerances. Retain the raw outcome,
exit and any refusal. Neither set of measurements is authorized by this draft.

## Rollback Plan

Restore the original light values and resave before downgrading. Keep a
pre-change copy for older readers. Revert the implementation by normal PR
if needed.

## Definition of Done

Follow the repository Definition of Done above. Record verification
limitations and any required human decisions in the implementation PR.
