# Plan 0355: Procedural Physical Sky Atmosphere & Drifting Cloud Shadows (C ABI v1.39)

- **Spec:** [Spec 0355](../specs/0355-procedural-sky-and-cloud-shadows.md) | **Status:** Approved (slmao, 2026-12-30) | **Author:** slmao

## Objective

Implement Spec 0355 (analytical Rayleigh/Mie sky + drifting 4-octave cumulus cloud dome + lockstep directional cloud shadows + cached CPU L2 Sky SH + C ABI `v1.39` + `ILightView.SetSkyAtmosphere`) with Fatal-VVL GPU verification and live Tidefront V0.10g Dusk/Storm/Noon weather integration.

## Milestones

1. **CameraUniform Tail, Shared Sky/Cloud Math & Shaders (R1–R2):**
   - Add `SkyAtmosphereData` (`112 B`, offset `14,704`) to `scene_extraction.{h,cpp}` (`kCameraUniformBufferSizeBytes = 14,816`) and the 5 `#ifdef ATLANTIS_PLANAR_REFLECTION` shaders (`deferred_opaque_probe/camera.slang`, `pbr_ibl*.slang`, `pbr_direct_lit*.slang`).
   - Add `shaders/common/procedural_sky.slang` (4-octave drifting FBM clouds, `evaluateCloudShadowFactor`, `evaluateProceduralSky`).
   - Wire `evaluateCloudShadowFactor` into `shaders/common/directional_shadow.slang` (`computeShadowFactor` & `computeShadowFactorNoDeriv`); wire `evaluateProceduralSky` into `shaders/deferred_opaque_probe/resolve.slang` and `shaders/water_surface/water_surface.slang`.
   - Add `shaders/sky/procedural_sky.slang`, register `sky/procedural_sky` (`VERTEX_ID sky`, `GROUPS windows_deferred runtime android`, `SAMPLER_COUNT 0`) in `shaders/CMakeLists.txt`, and update `shader_manifest_tests.cpp` (`<= 67` VS, `<= 279` total graphics, `<= 21` CS, Android `89/3`) + `pbr_reflection_cross_check_tests.cpp` + `scene_extraction_tests.cpp`.
2. **Renderer Forward Sky Dispatch & Runtime Host + Cached L2 Sky SH (R2–R3):**
   - Add `rhi::Pipeline* proceduralSkyPipeline = nullptr` and `bool useProceduralSky = false` to `FrameRenderParams` / `SceneRenderBindings` (`renderer.{h,cpp}`, `scene_render_pipeline.{h,cpp}`) so Forward binds `proceduralSkyPipeline` cleanly without requiring `EnvironmentLighting`.
   - Add `SkyAtmosphereSettings`, validation, `setSkyAtmosphere`/`clearSkyAtmosphere` to `DynamicLightHost` (`light_host.{h,cpp}`), cached 256-sample CPU L2 Sky SH generator in `scene_extraction.{h,cpp}`, and lazy `proceduralSkyPipeline` creation + upload in `runtime_application.{h,cpp}` & `frame_capture.cpp`.
3. **C ABI `v1.39`, C# `Atlantis.Engine` & Full Verification (R3):**
   - Bump `ATLANTIS_CAPI_VERSION_MINOR = 39u`, add `AtlantisSkyAtmosphereV1` (`112 B`) and `atlantis_rt_{set,clear}_sky_atmosphere` (`atlantis_runtime_capi.h`, `runtime_capi.cpp`, `capi_header_c11_test.c`, `project_model_tests.cpp` `1.39.`).
   - Add C# `SkyAtmosphereSettings` (`.Off`, `.ClearDay`, `.GoldenDusk`, `.StormOvercast`), `ILightView`, `HeadlessLightView`, `GameHost`, `Native*` (`SupportsSkyAtmosphere => _abiMinor >= 39u`, `0 B` alloc), and `Atlantis.Engine.Tests` `sky-atmosphere`.
   - Add Fatal-VVL GPU test `tests/vulkan_backend/procedural_sky_and_cloud_shadows_gpu_tests.cpp` (off-identity, Deferred & Forward zenith/horizon/sun disk, Storm vs Clear sky contrast, cloud shadow spatial contrast & wind-offset motion, clean clear); verify all `169/169` image regressions bit-identical and stage `v1.39.0` Windows SDK.
4. **Tidefront V0.10g Integration, Visual Verification & PR:**
   - Wire `CreateSkyAtmosphereSettings(AtmospherePreset, float timeSeconds)` into `D:\Tidefront\EstuaryModule.cs` (drifting river-valley cloud shadows + Dusk/Storm/Noon synced procedural sky & water reflections + self-test #33 `0 B` alloc), capture multi-angle Fatal-VVL screenshots (Dusk, Storm, Noon + horizon/water reflection check), run docs hygiene, and open PR.

## Files Touched (expected)

- `shaders/{CMakeLists.txt,common/{procedural_sky,directional_shadow}.slang,sky/procedural_sky.slang,deferred_opaque_probe/{camera,resolve}.slang,water_surface/water_surface.slang,pbr_ibl/pbr_ibl.slang,pbr_ibl_normal_map/pbr_ibl_normal_map.slang,pbr_direct_lit/pbr_direct_lit.slang,pbr_direct_lit_normal_map/pbr_direct_lit_normal_map.slang}`
- `src/renderer/{include/atlantis/renderer,src}/{renderer,scene_render_pipeline}.*`
- `src/runtime/{include/atlantis/runtime/{scene_extraction,light_host,runtime_application}.h,src/{scene_extraction,light_host,runtime_application,frame_capture}.cpp}`
- `src/runtime/capi/{include/atlantis/runtime_capi/atlantis_runtime_capi.h,src/runtime_capi.cpp}`
- `src/csharp/Atlantis.Engine/{LightTypes.cs,GameHost.cs,Native/{NativeMethods,NativeTypes,NativeRuntimeBridge}.cs}`
- `tests/{shader_system,runtime,runtime/capi,tools/project_model,vulkan_backend,csharp}/`

## Sequencing & Dependencies

M1 → M2 → M3 → M4 (CameraUniform + shaders + reflection tests → Renderer/Runtime host + L2 Sky SH → C ABI `v1.39` + C# + Fatal-VVL GPU/golden verification → Tidefront V0.10g visual verification & PR).

## Verification Checklist

- [x] `spirv-val --target-env vulkan1.0` clean; `atlantis_shader_system_tests` pass (`<= 67` VS, `<= 279` total graphics, `<= 21` CS, Android `89/3`); `sky_reflection_tests` & `pbr_reflection_cross_check_tests` pass.
- [x] Unit tests pass: `scene_extraction_tests` (`14,816 B` UBO + L2 Sky SH), `light_host_tests` (validation/clear), C11 `v1.39`, `project_model` `1.39.`, C# `sky-atmosphere` (`0 B` steady-state alloc).
- [x] Fatal-VVL GPU tests (`procedural_sky_and_cloud_shadows_gpu_tests.cpp`): off-identity, Deferred & Forward procedural sky gradient + sun disk, Storm vs Clear sky tint, drifting ground cloud shadow spatial modulation & wind drift, and clean clear (`0` VVL errors).
- [x] All `169/169` `atlantis_image_regression_gpu_tests` bit-identical; `git diff --check` and docs relative links clean.
- [x] Live Tidefront V0.10g Dusk/Storm/Noon screenshots (drifting cloud shadows on river valley + synced water/sky reflections) verified under Fatal VVL (`0` errors) and 33/33 self-tests (`0 B` alloc).

## Rollback & DoD

Revert cleanly (strictly additive; `0` passes, `0 B` VRAM, and exact early-out when `enabled == false` and `cloudShadowStrength == 0`; legacy `sky.slang` and C ABI `v1.13`–`v1.38` untouched). Follows [definition-of-done.md](../process/definition-of-done.md).
