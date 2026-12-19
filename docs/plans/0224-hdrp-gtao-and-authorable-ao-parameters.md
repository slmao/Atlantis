# Plan 0224 — HDRP-Aligned GTAO Formulation and Authorable Camera AO Parameters

- **Spec:** [Spec 0224](../specs/0224-hdrp-gtao-and-authorable-ao-parameters.md)
- **Status:** Approved
- **Author:** Antigravity
- **Joint Human Review:** Approved in PR #620 (`a744587f`)

## Objective

Implement Spec 0224 R1–R4: optional lossless `ambient_occlusion_params` camera group (source v25, artifact v22, World `CameraAmbientOcclusion`), HDRP-aligned GTAO shader upgrade with `48 B` pass push constants and `ATLANTIS_SCREEN_AO_STRENGTH=1.0`, full verification with zero golden churn, and Bistro P5.27 5-view live verification.

## Milestones / Task Breakdown

1. **R1/R2 — Asset System, World & Generated Bindings** (follows Spec 0220 precedent):
   - Add `DecodedCameraAmbientOcclusion` / `CameraAmbientOcclusion` (`intensity=1.0f`, `radius=2.5f`, `maxRadiusPixels=80.0f`) and domain validation (`intensity ∈ (0, 4]`, `radius ∈ [0.25, 16.0]`, `maxRadiusPixels ∈ [16.0, 256.0]`).
   - Add lossless `ambient_occlusion_params=<i r maxPx>` in `scene_source.{h,cpp}` (`kSceneAmbientOcclusionParamsSourceVersion = 25`), artifact schema **v22** (`32768U`, 12-byte trailer) in `scene_artifact.{h,cpp}`, semantic version `13 → 14`, and `cook_scene` / `decode_scene` / `asset_catalog` / `cook_command` wiring.
   - Add trailing `CameraAmbientOcclusion` to `world/camera.h`; wire `world_schema.cpp`, `scene_instantiation.cpp`, and `property_access.cpp`.
   - Regenerate `world.h`, `World.g.cs`, and `codec_vectors.jsonl`. No C ABI bump.
2. **R3 — Shader & Push-Constant Plumbing**:
   - Upgrade `shaders/ambient_occlusion/ambient_occlusion.slang` to `AmbientOcclusionPassConstants` (`48 B`), HDRP `GTAO.compute` 4×8 horizon search (`UpdateHorizon` `1 - d²/R²` + `0.03` thickness heuristic, top-left depth representative, resolution-scaled `maxRadiusPixels`, no `projLen`), and post-resolve `pow(saturate(vis), intensity)`.
   - Pad `shaders/depth_of_field/depth_of_field.slang` and `DepthOfFieldConstants` (`32 → 48 B`) for shared `VERTEX_ID ambient_occlusion/ao`.
   - Update `shaders/CMakeLists.txt` (`VERTEX_PUSH_BYTES 48`, `FRAGMENT_PUSH_BYTES 48` on `ambient_occlusion/ao`, `ambient_occlusion/resolve`, `depth_of_field`; `ATLANTIS_SCREEN_AO_STRENGTH=1.0`) and `src/tools/shader_compiler/compile_and_validate.cpp` (`32 → 48` for those 3 contracts). Zero new `.spv` files.
3. **R3/R4 — Renderer & Runtime Wiring**:
   - Keep `AmbientOcclusionConstants` (`32 B`) intact for `ScreenSpaceDiffuseGiConstants`; add `AmbientOcclusionPassConstants` (`48 B`) and `ViewAmbientOcclusionSettings` in `renderer.h`, `scene_render_pipeline.{h,cpp}`, `view_effects.cpp`, and `renderer.cpp`.
   - Wire `camera.ambientOcclusionParams` through `runtime_application.cpp` and `frame_capture.cpp` (both windowed and capture paths).
4. **Tests, Bistro P5.27 Live Verification & Gates**:
   - Update schema/conformance/authoring/world/C# test pins; add `[spec0224]` asset round-trip/domain unit test and `[spec0224]` GPU test (`intensity`/`radius` behavior + Fatal VVL).
   - Run full non-GPU + GPU CTest + `161/161` image regressions (zero golden refresh).
   - Run Bistro off-default invariance check (`spec0224_default`) and authored AO run (`ambient_occlusion_params=1.63 4 80`, `spec0224_ao`); visually inspect finals + AO buffer vs Unity.
   - Run `--gate --applies`, formal perf gate, and note Android build status.

## Files / Modules Touched (expected)

- **Shaders & Compiler:** `shaders/ambient_occlusion/ambient_occlusion.slang`, `shaders/depth_of_field/depth_of_field.slang`, `shaders/CMakeLists.txt`, `src/tools/shader_compiler/compile_and_validate.cpp`
- **Asset System:** `src/asset_system/{include/atlantis/asset_system,src}/{scene_artifact,scene_semantic_schema,scene_semantic_types,scene_source,scene_types,validated_scene_data,asset_catalog,asset_system_schema,authoring_scene_mapping,cook_scene,decode_scene}.{h,cpp}`, `src/tools/asset_cooker/cook_command.cpp`
- **World / Generated:** `src/world/{include/atlantis/world/camera.h,src/{world_schema,scene_instantiation,access/property_access}.cpp}`, `src/gameplay_sdk/include/atlantis/gameplay/generated/world.h`, `src/csharp/Atlantis.Gameplay/Generated/World.g.cs`, `tests/csharp/conformance/codec_vectors.jsonl`
- **Renderer / Runtime:** `src/renderer/{include/atlantis/renderer/{renderer,scene_render_pipeline}.h,src/{renderer,scene_render_pipeline,view_effects}.cpp}`, `src/runtime/src/{runtime_application,frame_capture}.cpp`
- **Tests:** `tests/asset_system/{asset_system_schema,scene_conformance,scene_semantic_schema,scene_semantic_types,scene_source}_tests.cpp`, `tests/authoring/{authoring_session,authoring_validity}_tests.cpp`, `tests/world/{schema_uniqueness,world_access_property,world_schema}_tests.cpp`, `tests/csharp/Atlantis.Gameplay.Tests/GeneratedSuite.cs`, `tests/runtime/runtime_smoke_gpu_tests.cpp`, and any direct `DepthOfFieldConstants` / `AmbientOcclusionInput` push-size tests (`tests/renderer/`, `tests/runtime/`).

## Sequencing & Dependencies

1 → 2 → 3 → 4. Asset/World schema lands first; shader push-constant layout (`48 B`) aligns with `compile_and_validate` and Renderer before GPU tests.

## Verification Checklist

- [x] Unit tests (R1, R2): v25 grammar round-trip, default omission, domain refusals, v22 cook/decode conformance, World/Authoring schema & generated C++/C# bindings.
- [x] GPU tests (R3, R4): `[spec0214]` passes unchanged; `[spec0224]` verifies `intensity` monotonicity, `radius` reach, sky `255` invariance, Fatal VVL clean.
- [x] Image regression: `161/161` existing goldens pass unchanged (**zero golden refresh**).
- [x] Full non-GPU & GPU CTest pass under Fatal VVL; `shader_manifest.json` stays `149`.
- [x] Bistro 5-view live run (`ambient_occlusion_params=1.63 4 80`): 5V MAE `≤ 12.1` (target `≈ 11.5–11.8` from `13.90`), no view regresses `> 0.3` vs P5.26, `0` bad HDR.
- [x] Gates: `--gate --applies`, `--gate --scene integrated_showcase_demo --json` (report verdict/exit honestly), Android build status note.

## Rollback Plan

Revert the implementation PR. Scenes without `ambient_occlusion_params` stay on v16–v24 and remain readable by older binaries; revert Bistro content `.scene.txt` edits independently if needed.

## Definition of Done

Per [docs/process/definition-of-done.md](../process/definition-of-done.md), with zero golden refresh expected.
