# Plan 0230 — Cascaded Directional Shadows and Alpha-Tested (`Mask`) Shadow Casters

- **Status:** Approved
- **Spec:** [Spec 0230](../specs/0230-cascaded-directional-shadows-and-mask-casters.md)
- **ADR:** [ADR 0271](../adr/0271-cascaded-directional-shadow-atlas-and-alpha-tested-casters.md)
- **Approval:** Approved in PR #632 (`72443e14`)
- **Created:** 2026-12-19

## Scope & File Map

| Stage | Module(s) | Files |
|---|---|---|
| **M1: Schema, Codec & Bindings** | Asset System, World, Authoring, Tools, SDKs, Editor App | `src/asset_system/include/atlantis/asset_system/{scene_types.h,scene_semantic_types.h,scene_semantic_schema.h,scene_source.h,scene_artifact.h,validated_scene_data.h}`, `src/asset_system/src/{asset_catalog.cpp,asset_system_schema.cpp,authoring_scene_mapping.cpp,cook_scene.cpp,decode_scene.cpp,scene_artifact.cpp,scene_semantic_schema.cpp,scene_source.cpp}`, `src/world/include/atlantis/world/light.h`, `src/world/src/{scene_instantiation.cpp,world_schema.cpp}`, `src/authoring/src/document_validation.cpp`, `src/tools/asset_cooker/cook_command.cpp`, `src/gameplay_sdk/include/atlantis/gameplay/generated/world.h`, `src/csharp/Atlantis.Gameplay/Generated/World.g.cs`, `src/editor_app/Atlantis.Editor.Model/SceneObjectPresets.cs`, `src/editor_app/Atlantis.Editor/MainWindow.Inspector.cs` |
| **M2: Shaders & UBO Layout** | Shaders, Runtime (headers) | `shaders/shadow_cast/shadow_cast_mask.slang` (new), `shaders/CMakeLists.txt`, `shaders/common/directional_shadow.slang`, `shaders/deferred_opaque_probe/{camera.slang,resolve.slang}`, `shaders/pbr_direct_lit/pbr_direct_lit.slang`, `shaders/pbr_direct_lit_normal_map/pbr_direct_lit_normal_map.slang`, `shaders/pbr_ibl/pbr_ibl.slang`, `shaders/pbr_ibl_normal_map/pbr_ibl_normal_map.slang`, `src/runtime/include/atlantis/runtime/scene_extraction.h` |
| **M3: Cascade Math, Renderer & Runtime Wiring** | Renderer, Runtime | `src/runtime/src/{scene_extraction.cpp,runtime_application.cpp,frame_capture.cpp}`, `src/renderer/include/atlantis/renderer/{renderer.h,scene_render_pipeline.h}`, `src/renderer/src/{renderer.cpp,scene_render_pipeline.cpp,view_effects.cpp}` |
| **M4: Tests & Verification** | Tests | `tests/asset_system/{asset_catalog_tests.cpp,asset_system_schema_tests.cpp,scene_conformance_tests.cpp,scene_semantic_schema_tests.cpp,scene_semantic_types_tests.cpp,scene_source_tests.cpp}`, `tests/authoring/{authoring_session_tests.cpp,authoring_validity_tests.cpp}`, `tests/world/{scene_world_alignment_tests.cpp,schema_uniqueness_tests.cpp,world_schema_tests.cpp}`, `tests/csharp/conformance/codec_vectors.jsonl`, `tests/csharp/Atlantis.Gameplay.Tests/GeneratedSuite.cs`, `src/editor_app/Atlantis.Editor.Model.Tests/SceneObjectCreationTests.cs`, `tests/runtime/{scene_extraction_tests.cpp,scene_load_tests.cpp,runtime_smoke_gpu_tests.cpp}` |

## Ordered Task Breakdown

1. **M1 — Authoring, Persistence, and Generated Bindings (R1):**
   - Add `float shadowCascadeDistance = 0.0f` (`kMaxDirectionalShadowCascadeDistance = 500.0f`) to `DecodedLight`, `scene::Light`, and `world::Light`; enforce `[0.0f, 500.0f]` and point-light `== 0.0f` (`Constraint::DirectionalShadowCascadeDistance`).
   - Add scene source v26 token `shadow_cascade_distance=<float>` (after optional `shadow_pcf=1`, omitted when `0.0f`) and cooked artifact v23 (extension bit `65536`, trailing LE float per node record, minimal-version selection).
   - Advance `kSemanticVersion`, `kSceneSourceSemanticVersion`, `kSceneArtifactSemanticVersion` `14 → 15`; regenerate C++ (`world.h`), C# (`World.g.cs`), and `codec_vectors.jsonl`; update Editor App presets/inspector.
   - Build and run asset_system, world, authoring, and C# tests.
2. **M2 — Shaders & 16 KB-Safe Camera UBO Tail (R3, R4):**
   - Add `shaders/shadow_cast/shadow_cast_mask.slang` and register `shadow_cast/mask` in `shaders/CMakeLists.txt` (`GROUPS core runtime android`, `UNIFORM_STAGES none`, `SAMPLER_COUNT 1`, `VERTEX_PUSH_BYTES 80`, `FRAGMENT_PUSH_BYTES 80`).
   - Repurpose `FrameLightingData::_pad1` as `directionalShadowCascadeCount` and append `DirectionalShadowCascadeData` (320 B) after `ClusterLightData` (`kCameraUniformBufferSizeBytes = 13648`, planar receiver `13664 <= 16384`).
   - Mirror the UBO fields in `deferred_opaque_probe/camera.slang` and the 4 `pbr_*.slang` shaders; update `directional_shadow.slang` (`computeShadowFactor(worldPosition, normal, ndotl)`) and its 5 call sites.
   - Compile all shaders and confirm `shader_manifest.json` has `150` entries and zero reflection errors.
3. **M3 — Cascade Computation, Atlas Pass, and Runtime Integration (R2, R3, R4):**
   - Implement `computeDirectionalShadowCascades(...)` in `scene_extraction.cpp` (unjittered camera frustum slice minimal spheres, HDRP `0.05/0.15/0.30/1.00` splits, light-space XY texel snapping, `max(100, 2R)` pullback, `R + 16` back extent).
   - Add `DirectionalShadowCascadeInput` to `FrameRenderParams`; in `Renderer::drawFrame()`, bind `directionalCascades->atlas` and render all 4 tiles inside the existing `"shadow"` pass (per-cascade frustum culling, opaque `local_shadow/cast` batch + per-texture `shadow_cast/mask` batch, skipping `Blend`).
   - In `SceneRenderPipeline` / `SceneRenderView` (`view_effects.cpp` & `scene_render_pipeline.cpp`), lazily allocate the 2×2 cascade atlas (`4096×4096` desktop / `2048×2048` fallback & Android), reuse `local_shadow/cast` for opaque cascades, and maintain the per-`(SampledTexture*, Sampler*)` `maskShadowCasters` pipeline cache (cleared in `resetViewForSceneReload`).
   - Wire live frames (`runtime_application.cpp`), `temporalContent` digest, and isolated/diagnostic captures (`frame_capture.cpp`, including `prepareIsolatedBindings` pipeline registration).
4. **M4 — Tests, Full Verification, and Bistro P5.29 Live Validation:**
   - Update schema/conformance tests and add unit tests for `computeDirectionalShadowCascades` (R2) and `[spec0230]` Fatal-VVL GPU tests covering distant cascade occlusion, multi-texture `Mask` alpha-tested shadow casting, and `captureDirectionalShadowDiagnostic` (R3, R4).
   - Run full non-GPU + GPU CTest suites, `161/161` image regressions (zero golden refresh), perf gate (`--gate --applies` + formal scene gate), and Bistro P5.29 5-view live verification (`shadow_cascade_distance=150` on Exterior `01`–`03`, unchanged Interior `04`–`05`); archive comparison plates and report in `Alignment/P5.29/`.

## Verification Checklist (Mapped to Spec 0230)

- [x] **R1:** Asset System v26/v23 round-trip, rejection, semantic v15, World, Authoring, C++/C# SDK conformance, and Editor App tests pass.
- [x] **R2:** Cascade split monotonicity, 8-corner sphere containment, texel-snap translation stability, rotation invariance, and `kCameraUniformBufferSizeBytes == 13648 <= 16384` unit tests pass.
- [x] **R3:** `shader_manifest.json` has `150` entries (`shadow_cast/mask` included); `[spec0230]` GPU tests verify distant >32 m occlusion, multi-texture `Mask` alpha discard vs opaque shadow casting, and clean Fatal VVL with zero descriptor-set mutation errors.
- [x] **R4:** Deferred, Forward PBR, Planar Reflection, and `captureDirectionalShadowDiagnostic` pass under Fatal VVL; `161/161` existing image regressions pass with **zero golden refresh** (including `cutout_demo`).
- [x] **Perf & Bistro:** `--gate --applies` + formal perf gate executed and reported; Bistro P5.29 5-view MAE `< 10.0` with `0` bad HDR pixels and unchanged Interior `04`/`05`.
