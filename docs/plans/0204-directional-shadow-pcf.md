# Plan 0204 — Optional directional shadow filtering

- **Spec:** [Spec 0204](../specs/0204-directional-shadow-pcf.md)
- **Status:** Draft
- **Author:** Codex
- **Joint Human Review:** Pending explicit joint approval of Spec and Plan, acceptance of [ADR 0245](../adr/0245-directional-shadow-pcf.md) and authorization through verification and a review-ready implementation PR after design merge.

## Objective

Test an opt-in, four-comparison directional shadow filter in real Forward
and Deferred frames while preserving the previous default. Keep the
published P5.18 scenes untouched throughout the implementation trial.

## Milestones / Task Breakdown

1. **R3, R4.** Freeze the pre-change binary, assets, shaders, device,
   registered cameras and references. Verify P5.18 reproduction and
   establish fresh Off histories and fixed masks before enabling PCF.
2. **R1.** Add reflected data, validation and serialization per ADR 0245.
   Test old and new scenes, catalog dependencies and ordinary Editor use.
3. **R2.** Propagate the selected setting, check temporal invalidation and
   implement the shared shader calculation on the current receivers.
   Run focused CPU, shader and GPU tests as each layer changes.
4. **R2–R4.** Verify the final build and gather visuals before timing.
   Report gates, device coverage, remaining differences, human decisions
   and any failures in the implementation PR.

## Files / Modules Touched (expected)

| Area | Planned scope |
|---|---|
| Asset System | Under `src/asset_system/`, the headers and implementations of `scene_types`, `scene_semantic_types`, `scene_semantic_schema`, `asset_system_schema`, `authoring_scene_mapping`, `scene_source`, `scene_artifact`, `cook_scene` and `asset_catalog`. Include existing validated scene data declarations as needed. |
| Admission and authoring | `src/tools/asset_cooker/cook_command.cpp`, `src/runtime/src/scene_load.cpp`, `src/authoring/src/document_validation.cpp`, `src/world/include/atlantis/world/light.h` and `src/world/src/scene_instantiation.cpp`. |
| Editor App | Under `src/editor_app/`, `Atlantis.Editor.Model/SceneObjectPresets.cs`, `Atlantis.Editor/MainWindow.Inspector.cs` and corresponding creation and Inspector tests. Use the existing schema surface. |
| Runtime | `src/runtime/include/atlantis/runtime/scene_extraction.h` and `src/runtime/src/{scene_extraction,runtime_application,frame_capture}.cpp`. Reuse existing history keys and capture flow. |
| Shaders | `shaders/common/directional_shadow.slang` and dependency registration only in `shaders/CMakeLists.txt`. Under `shaders/`, the four `pbr_direct_lit` and `pbr_ibl` entries including their normal-map variants and `deferred_opaque_probe/{camera,lighting,resolve}.slang`. In `lit_textured` and the anisotropic, clearcoat and sheen IBL entries with and without normal maps, limit changes to mirroring the light record. |
| Tests and evidence | Existing scene, catalog, schema, authoring, World, extraction, Deferred, shader reflection and shadow tests under `tests/{asset_system,authoring,world,runtime,shader_system,image_regression}`. Extend existing test units and fixtures. Regenerate `tests/csharp/conformance/codec_vectors.jsonl` through existing tooling if affected. Include review results under `docs/images/0204/`. Keep external assets and captures local. |

## Sequencing & Dependencies

Obtain the joint sign-off and ADR acceptance and merge the design before
implementation. No renderer resource, additional permutation, RHI, tool
dependency, CI or external scene edit is required. Resolve scope changes
per [AGENTS.md](../../AGENTS.md). Use one final build for paired evidence.

## Verification Checklist

- [ ] **R1.** Exercise old source and cooked fixtures, minimal reversion,
  v23/v20 with and without Black, optional width, offset and all camera
  groups. Include LUT dependencies on inactive and zero-strength cameras,
  missing edges and wrong owners. Reject bad versions, flags, counts,
  values, truncated records, misplaced fields, duplicate lights and Point
  misuse. Check default construction, reflected schema version and field
  stability, atomic kind changes, CLI round trip, Inspector Apply, undo,
  redo, save and independent reopen.
- [ ] **R2.** Assert GPU record offset 12, size 32 and unchanged enclosing
  layout. Test absent light, Off, On and reset. Exercise the no-caster
  diagnostic, out-of-bounds center, exact bias equality, clamp at each map
  edge, texel center, half-texel and asymmetric fractions on known depth
  patterns against an independent CPU calculation. Inspect actual SPIR-V
  and live bindings. Verify the original D32, matrix, caster hash, sampler,
  draw counts, graph structure and resource allocations in paired runs.
- [ ] **R2.** Verify Forward and Deferred on opaque and masked receivers,
  existing transparent and reflection consumers where applicable, plus
  direct-only, ambient-only, point-only and emissive controls. Test effective
  path fallback, live history reset on change, no repeated reset on steady
  frames, window recreation, headless output and isolated screenshots.
- [ ] **R3.** Run the image protocol below. Include final captures, controls,
  maps, measured support, full-frame and enlarged losses and improvements.
  Record human static and motion review separately.
- [ ] **R4.** Verify original output pixel by pixel on all five P5.18 views
  with Off and after reset and reopen. Check the original daytime corner
  and terrace and legacy depth offset. Run affected unit, integration,
  headless and image tests under the [testing strategy](../process/testing-strategy.md).
  Preserve goldens and require human review of any differences.
- [ ] **R4.** Run applicable Windows and Android builds, Vulkan validation
  with zero warnings and errors, and device smoke checks on both states.
  Name the Android device and report any outstanding checks. Execute the
  timing protocol and applicable formal gate independently.

### Image protocol

- Use the P5.18 Windows exterior, 1920 × 1080, Unity HDRP DX11 NoDOF
  references and registered Atlantis Deferred 01/02/03 cameras. Reproduce
  frames 53/57/45 with identical cold start, camera sequence, jitter and
  history length for each state. Keep AO, SSGI, TAA, +3 EV, 33³ LUT,
  sun, 32 m width and 8 m depth offset fixed. Leave bloom, DoF and shadow
  grading off. Use original captures for scoring. Replay probes may
  extract visibility separately. Verify each restoration and retain
  failures. Do not select different frames to improve scores.
- Compare unwarped same-coordinate pixels. Use the registered 0.625 Unity
  depth scale, valid depth in both, relative depth difference below 0.5%,
  3×3 depth span below 2% of center in both, then erode by one pixel.
  Require normal angle below 10°, zero Atlantis emissive payload and
  unshadowed direct mean RGB above 0.003 in both linear light buffers.
  Scale Unity HDR by the fixed P1 factor 0.03878069296479225. Horizontal
  support additionally requires both world-space normals to have Y > 0.8.
- Estimate Unity visibility by clamping `sum(original − sunOff) /
  sum(shadowDimmerZero − sunOff)` to [0,1] over RGB. Retain the verified
  controls for the same capture. Recover Atlantis visibility from its
  actual comparison output. On all valid support mark Unity values in
  (0.05,0.95) and 3×3 crossings of 0.5 in Unity or Off. Dilate the union
  by three pixels using a square, then intersect with horizontal support
  to obtain the edge band. Stable lit means horizontal, outside this band
  and both Unity and Off at least 0.5. Freeze all masks before On.
- Report per-view horizontal visibility and direct-light MAE, missed and
  excess blocked counts at 0.5, edge and whole-frame RGB8 MAE and whole-frame
  linear HDR MAE after SSGI against the Unity lighting reference. Use the
  mean of absolute differences across pixels and channels. Include stable
  lit losses and flips. Also report the [Plan 0185](0185-directional-shadow-coverage.md)
  road rectangles using this protocol. Apply Spec R3 per view.
- On 02 compare every pixel of the menu [608,683) × [600,721), sunny
  paving [126,170) × [862,885), paint [1655,1701) × [801,832) and road
  points (210,721), (400,733) at Resolve, post-SSGI and final output.
  Use top-left coordinates. Record every exception. Inspect the 02 loss
  clusters around (1752,774) and (1483,1003). Move each camera 0.25 m
  right without rotating, then stop. Review thin shadows, shimmer,
  ghosting, peter-panning and leaks before and after settling.
- A P5.19 exploratory batch failed its initial 01 HDR check. A separate
  03 reflection trial failed restoration at one HDR pixel. Isolated
  repeats passed. Preserve raw checks and diagnose any product discrepancy
  independently. No default or restoration tolerance is proposed.

### Proposed measurement budget

After technical preflight use RX 7900 XT at 1920 × 1080, verified Deferred
and the existing scene timing path. For each of 01/02/03 alternate order
across five matched Off/On pairs, 120 warm-up frames then 300 measured
frames each. Stop at 30 timing runs or the first invalid, refused or
mismatched run, including warm-up. Preserve every attempt and incomplete
pair. Further sampling requires approval. Report per-view median paired
whole-frame GPU p95 change against +0.50 ms and verify no GPU allocation
delta. No timings are authorized by this draft.

Separately run `atlantis_runtime --gate --applies` on the final change and
execute the selected [Windows gate](../process/performance-contract.md)
with the existing protocol, baseline, tolerances and stop rules. Retain
raw verdict, exit code and any refusal. No baseline refresh.

## Rollback Plan

Keep the previous binary and scene copies. Switch Off and resave in the
new reader before downgrading. Restore originals if necessary. Revert
implementation through normal review.

## Definition of Done

Follow the [Definition of Done](../process/definition-of-done.md) and
record evidence, outstanding gates, scope decisions and visual review
in the implementation PR. Keep release scene promotion separate.
