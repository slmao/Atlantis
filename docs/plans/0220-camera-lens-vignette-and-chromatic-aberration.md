# Plan 0220 — Camera Lens Vignette and Chromatic Aberration

- **Spec:** [Spec 0220](../specs/0220-camera-lens-vignette-and-chromatic-aberration.md)
- **Status:** Approved
- **Author:** Antigravity
- **Joint Human Review:** Approved (Design [PR #612](https://github.com/slmao/Atlantis/pull/612) merged as `95ed4511`)

## Objective

Implement Spec 0220 R1–R4: optional `vignette` and `chromatic_aberration` camera groups in scene grammar/artifact v21/World schema, `kApplyLens` (`constant_id(2)`) linear-HDR lens evaluation inside `output_transform.slang`, and full verification with zero golden churn.

## Milestones / Task Breakdown

1. **R1/R2 — Asset System, World & Generated Bindings** (follows DoF `b0965454` & Black Sky `09fd8916` precedents):
   - Add `vignette` / `chromatic_aberration` fields, domain checks, and lossless parse/serialize in `scene_source`, `scene_types`, `scene_semantic_types`, `scene_semantic_schema`, `authoring_scene`, `authoring_scene_mapping`, `validated_scene_data`, `cook_scene`, `decode_scene`, and `cook_command`.
   - Bump `scene_artifact.h` / `scene_artifact.cpp` to `kSceneLensArtifactSchemaVersion = 21` with two optional group bits.
   - Add trailing `CameraLens` to `world/camera.h`; wire `world_schema.cpp`, `scene_instantiation.cpp`, and `property_access.cpp`.
   - Regenerate `src/gameplay_sdk/include/atlantis/gameplay/generated/world.h`, `src/csharp/Atlantis.Gameplay/Generated/World.g.cs`, and `tests/csharp/conformance/codec_vectors.jsonl`. No C ABI version bump.
2. **R3 — `output_transform` Shader & Push Constants**:
   - Add `[[vk::constant_id(2)]] const bool kApplyLens = false;`, radial CA loop, procedural vignette multiply, and 7 appended push-constant floats in `shaders/output_transform/output_transform.slang`.
   - Update `FRAGMENT_PUSH_BYTES` (`32` / `44` / `48`; vertex stays `4`) on the 4 `output_transform_*` targets in `shaders/CMakeLists.txt`. Zero new `.spv` outputs.
3. **R3/R4 — Runtime & Renderer Wiring**:
   - Extract `CameraLens` into view settings in `src/runtime/src/scene_load.cpp` / `runtime_application.cpp` (and `frame_capture.cpp` if needed).
   - Extend `SceneRenderPipeline` (`scene_render_pipeline.{h,cpp}`) and `renderer.{h,cpp}` `output_transform` pass to bind `kApplyLens = true` pipelines when either effect is active and push the lens payload; keep `kApplyLens = false` otherwise.
4. **Tests, Bistro 5-View & Gates**:
   - Update/add unit tests, `[spec0220]` GPU test, run full non-GPU/GPU CTest + `161/161` image regressions under Fatal VVL.
   - Run Bistro 5-view live verification with `vignette=0.25 0.2 1 0 chromatic_aberration=0.07` and recalibrated EVs (`ext cam_ev=7.085`, `int cam_ev=1.635`).
   - Run `--gate --applies`, formal perf gate, and Android build check (report status honestly).

## Files / Modules Touched (expected)

- **Shaders:** `shaders/output_transform/output_transform.slang`, `shaders/CMakeLists.txt` (`FRAGMENT_PUSH_BYTES` only)
- **Asset System:** `src/asset_system/{include/atlantis/asset_system,src}/{authoring_scene,scene_artifact,scene_semantic_schema,scene_semantic_types,scene_source,scene_types,validated_scene_data,asset_system_schema,authoring_scene_mapping,cook_scene,decode_scene}.{h,cpp}`, `src/tools/asset_cooker/cook_command.cpp`
- **World / Generated:** `src/world/{include/atlantis/world/camera.h,src/{world_schema,scene_instantiation,access/property_access}.cpp}`, `src/gameplay_sdk/include/atlantis/gameplay/generated/world.h`, `src/csharp/Atlantis.Gameplay/Generated/World.g.cs`, `tests/csharp/conformance/codec_vectors.jsonl`
- **Renderer / Runtime:** `src/renderer/{include/atlantis/renderer,src}/{renderer,scene_render_pipeline}.{h,cpp}`, `src/runtime/{include/atlantis/runtime/runtime_application.h,src/{runtime_application,scene_load,frame_capture}.cpp}`
- **Tests:** `tests/asset_system/{asset_system_schema,scene_conformance,scene_semantic_schema,scene_semantic_types,scene_source}_tests.cpp`, `tests/world/{scene_bake,scene_world_alignment,schema_uniqueness,world_access_property,world_schema}_tests.cpp`, `tests/authoring/{authoring_session,authoring_validity}_tests.cpp`, `tests/csharp/Atlantis.Gameplay.Tests/GeneratedSuite.cs`, and `[spec0220]` GPU tests in `tests/runtime/pbr_render_gpu_tests.cpp`

## Sequencing & Dependencies

1 → 2 → 3 → 4. Asset/World schema must land before runtime extraction; shader push-constant layout must match renderer payload before GPU tests.

## Verification Checklist

- [ ] Unit tests (R1, R2): grammar round-trip, default omission, domain refusals, v21 decode, World schema/property access, generated bindings & codec vectors.
- [ ] GPU test (R3, R4): `[spec0220]` analytic vignette (`corner=0.7192 ± 1 RGB8` at `intensity=0.25, smoothness=0.2`), CA edge R-vs-B shift, off-path byte-identical.
- [ ] Image regression: `161/161` existing goldens pass unchanged (zero golden refresh).
- [ ] Full non-GPU & GPU CTest pass under Fatal VVL.
- [ ] Bistro 5-view live run: 5V MAE `≤14.4` (target `≈13.9` from `15.93`), no view regresses `>0.3` vs P5.25; `0` bad HDR.
- [ ] Gates: `--gate --applies`, `--gate --scene integrated_showcase_demo --json` (report verdict/exit honestly), Android build note.

## Rollback Plan

Revert the implementation PR. Scene artifacts without the two v21 group bits remain readable under older binaries; revert Bistro content `.scene.txt` edits independently if needed.

## Definition of Done

Per [docs/process/definition-of-done.md](../process/definition-of-done.md), with zero golden refresh expected.
