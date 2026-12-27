# Plan 0343: Filmic Tone Mapping (ACES / AgX), Color Grading Stack & Aerial-Perspective Sun-Scattering Fog

- **Spec:** [Spec 0343](../specs/0343-filmic-tonemap-color-grading-and-aerial-fog.md) | **Status:** Approved (slmao, 2026-12-27) | **Author:** slmao

## Objective

Deliver Spec 0343 (ACES Fitted & AgX tone mapping, analytical Color Grading Stack, and zero-UBO-growth dual-lobe Mie sun-scattering fog across Deferred/Forward/Water/Foliage/VFX, C ABI `v1.33`, and `ILightView`) with full Fatal-VVL verification and live Tidefront V0.10d atmospheric calibration against the target river-valley concept art.

## Milestones

1. **Shaders & Manifest (R1, R2):** Add `shaders/common/{filmic_tonemap.slang,aerial_fog.slang}`, extend `shaders/output_transform/output_transform.slang` (`ATLANTIS_FILMIC_GRADE`, `112 B` push constants), rename `FogData::_pad -> sunInscatter` in `camera.slang` + forward shaders and wire `applyFogSunInscattering` into Deferred Resolve, Water, Foliage, VFX, and Forward PBR/terrain shaders; register `output_transform_filmic` in `shaders/CMakeLists.txt` (`GROUPS core runtime android`) and update `tests/shader_system/shader_manifest_tests.cpp` (`<= 66` VS, `<= 273` total graphics, `<= 19` CS, `68` Android).
2. **Renderer & Output Transform Pipeline (R3):** Add `ToneMapOperator`, `ViewColorGradingSettings`, and `FilmicOutput` in `src/renderer/{include/atlantis/renderer,src}/{renderer,scene_render_pipeline}.*`; implement lazy `prepareFilmicOutput(...)` caching and wire `params.filmicOutput` into the existing `output_transform` pass in `renderer.cpp` (`0` new passes, `0 B` extra RT, untouched legacy default path).
3. **Runtime `DynamicLightHost`, C ABI `v1.33` & C# SDK (R4):** Rename `FogData::_pad -> sunInscatter` in `scene_extraction.h`, add `ColorGradingSettings` to `DynamicLightHost` (`light_host.*`), forward in `runtime_application.cpp` + `frame_capture.cpp`, bump `ATLANTIS_CAPI_VERSION_MINOR = 33u` with `AtlantisToneMapOperator` / `AtlantisColorGradingV1` (`80 B`) / `atlantis_rt_{set,clear}_color_grading` in `src/runtime/capi/`, and add C# `ToneMapOperator`, `ColorGradingSettings`, `ILightView.{Set,Clear}ColorGrading`, `HeadlessLightView`, and native bridge (`_abiMinor >= 33u`).
4. **Engine Verification:** Run `atlantis_shader_system_tests` (`spirv-val` Vulkan 1.0 purity), `atlantis_runtime_tests` (`DynamicLightHost` grading + `FogData::sunInscatter`), new Fatal-VVL GPU test `tests/vulkan_backend/filmic_tonemap_gpu_tests.cpp` (ACES/AgX vs Reinhard, grading controls, fog sun-inscatter directionality, `ShadowGrade`/`LookLut`/`Lens` composition, clear), `ctest -C Release -R "capi|project_model"` (C11 `v1.33` + `1.33.`), `Atlantis.Engine.Tests` (`0 B` steady-state alloc), and all `169/169` `atlantis_image_regression_gpu_tests`.
5. **Tidefront V0.10d Integration, Visual Calibration & PR:** Rebuild `v1.33` Windows SDK, wire atmosphere-calibrated filmic grading + aerial sun-inscattering in `D:\Tidefront\EstuaryModule.cs` (`GoldenDusk`, `ClearNoon`, `StormSquall`), republish standalone dist, verify 29+ self-tests, Fatal VVL (`0` errors), RenderDoc (`0 B` extra RT, `0` extra passes), multi-weather screenshots vs concept art, and open a clean PR.

## Files Touched (expected)

- `shaders/{CMakeLists.txt,common/{filmic_tonemap,aerial_fog}.slang,output_transform/output_transform.slang,deferred_opaque_probe/{camera,resolve}.slang,water_surface/water_surface.slang,foliage_scatter/foliage_scatter.slang,vfx_common/vfx_lighting.slang,pbr_*/pbr_*.slang}`
- `src/renderer/{include/atlantis/renderer,src}/{renderer,scene_render_pipeline}.*`
- `src/runtime/{include/atlantis/runtime/{scene_extraction,light_host,runtime_application}.h,src/{light_host,runtime_application,frame_capture}.cpp}`
- `src/runtime/capi/{include/atlantis/runtime_capi/atlantis_runtime_capi.h,src/runtime_capi.cpp}`
- `src/csharp/Atlantis.Engine/{LightTypes.cs,GameHost.cs,Native/{NativeMethods,NativeTypes,NativeRuntimeBridge}.cs}`
- `tests/{shader_system,runtime,runtime/capi,tools/project_model,vulkan_backend,csharp}/`

## Sequencing & Dependencies

M1 → M2 → M3 → M4 → M5 (Shaders & manifest → Renderer pipeline → Runtime/CAPI/C# host → Engine Fatal-VVL verification → Tidefront V0.10d calibration & PR).

## Verification Checklist

- [x] `spirv-val --target-env vulkan1.0` clean for `output_transform_filmic` and updated fog shaders; `atlantis_shader_system_tests` pass (`<= 66` VS, `<= 273` total graphics, `<= 19` CS, `68` Android).
- [x] Unit tests: `DynamicLightHost` color-grading validation & `FogData::sunInscatter`, C11 `v1.33`, `project_model` `1.33.`, C# `HeadlessLightView` (`0 B` steady-state alloc).
- [x] Fatal-VVL GPU tests (`filmic_tonemap_gpu_tests.cpp`): ACES Fitted & AgX highlight rolloff vs Reinhard, temperature/contrast/saturation/lift-gamma-gain, directional fog sun-inscattering lobe, composition with `ShadowGrade`/`LookLut`/`Lens`, and clean reset.
- [x] All `169/169` `atlantis_image_regression_gpu_tests` bit-identical; Linux CI docs-hygiene link check clean.
- [x] Live Tidefront V0.10d GoldenDusk / ClearNoon / StormSquall screenshots verified with Fatal VVL (`0` errors) and RenderDoc (`0 B` extra RT, `0` extra passes) against target concept art.

## Rollback & DoD

Revert cleanly (strictly additive; `0` RHI/Vulkan/RenderGraph/UBO-size changes; legacy default path and C ABI `v1.15`–`v1.32` untouched). Follows [definition-of-done.md](../process/definition-of-done.md).
