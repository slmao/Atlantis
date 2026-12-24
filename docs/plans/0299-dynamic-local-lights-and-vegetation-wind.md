# Plan 0299 — Dynamic Local Point/Spot Lights, Runtime Atmosphere Overrides, and Hardware-Instanced Vegetation Wind Sway (C ABI v1.20)

- **Spec:** [Spec 0299](../specs/0299-dynamic-local-lights-and-vegetation-wind.md)
- **ADR:** [ADR 0334](../adr/0334-dynamic-local-lights-camera-ubo-tail-and-instanced-vegetation-wind.md)
- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2026-12-24
- **Joint Human Review:** Approved (user, 2026-12-24; Q1/Q2/Q3 confirmed as recommended; renumbered from Plan 0289 / ADR 0326 / C ABI v1.19 to Plan 0299 / ADR 0334 / C ABI v1.20 on merge with `main` after PRs #706–#710)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Implement C ABI v1.20 / `Atlantis.Engine` immediate-mode dynamic Point & Spot lights, runtime sun/fog atmosphere overrides, and zero-variant hardware-instanced vegetation wind sway (with synchronized CSM shadow casters) across `shaders`, `Renderer`, `Runtime`, `Runtime C API`, and `Atlantis.Engine`.

## Milestones / Task Breakdown

1. **M1 — `CameraUniform` Additive Tail & Shared Wind / Spot-Cone Shaders (R1, R3):**
   - Extend `src/runtime/include/atlantis/runtime/scene_extraction.h` with `LocalLightSpotData` (offset `13,648`, `1,024` B) + `VegetationWindData` (offset `14,672`, `32` B), updating `kCameraUniformBufferSizeBytes` to `14,704` B (`+16 <= 16,384` B) and adding deterministic `packSpotConeHalf2()` helper.
   - Add `shaders/common/local_light_spot.slang` (`evaluateSpotAttenuation()`) and `shaders/common/vegetation_wind.slang` (`applyVegetationWind()`).
   - Update `CameraUniform` tail and spot-cone attenuation in `shaders/deferred_opaque_probe/{camera.slang,resolve.slang,write.slang,record_vertex.slang}`, `shaders/pbr_direct_lit*`, `shaders/pbr_ibl*`, `shaders/pbr_clearcoat_ibl*`, `shaders/pbr_sheen_ibl*`, `shaders/pbr_anisotropic_ibl*`, and `shaders/lit_textured/lit_textured.slang`.
   - Extend `PbrPushConstants` (`112 → 128` B) in `src/renderer/src/pbr_push_constants.h` and `shaders/instanced/{instanced_geometry.slang,instanced_shadow.slang}`, wiring `applyVegetationWind()` into primary `PbrDirectLit` (non-instanced & instanced) and instanced CSM shadow casters (`CLIP` + `MASK`).
   - Recompile shader manifests and verify all offsets/strides via live `slangc` reflection in `tests/runtime/pbr_reflection_cross_check_tests.cpp`.

2. **M2 — Runtime `DynamicLightHost`, `WindHost`, Renderer Plumbing & `runFrame()` Merge (R2, R3):**
   - Implement `DynamicLightHost` (`src/runtime/include/atlantis/runtime/light_host.h`, `src/runtime/src/light_host.cpp`): atomic validation, deterministic priority + nearest-camera truncation when static + dynamic local lights exceed `64`, and optional sun/fog atmosphere override application.
   - Implement `WindHost` (`src/runtime/include/atlantis/runtime/wind_host.h`, `src/runtime/src/wind_host.cpp`): global wind state and `AssetGuid`-keyed `MeshWindProfile` registry with automatic `MeshLodGroup` inheritance.
   - Add trailing inert wind fields (`windAmplitude`, `windHeightAnchor`, `windFrequency`) to `renderer::DrawItem` and `FrameWindParams` on `FrameRenderParams`; update `renderer.cpp` to populate `PbrPushConstants` wind fields and route wind-active shadow casters (`windAmplitude > 0 && windStrength > 0`) through the 1-or-N-instance `instanced_shadow` path.
   - Integrate `DynamicLightHost` and `WindHost` into `RuntimeApplication::runFrame()` (merging lights before `buildClusterLightData()`, uploading `LocalLightSpotData` + `VegetationWindData` to `CameraUniform` and `frame_capture.cpp` / `mesh_preview.cpp`, folding spot/fog overrides into `temporalContent()`, and clearing dynamic state on scene swap).

3. **M3 — C ABI v1.20 & Managed `Atlantis.Engine` `ILightView` / `IWindView` (R4, R5):**
   - Bump `ATLANTIS_CAPI_VERSION_MINOR` to `20u` in `src/runtime/capi/include/atlantis/runtime_capi/atlantis_runtime_capi.h` and implement the 5 additive functions in `src/runtime/capi/src/runtime_capi.cpp`.
   - Add `LightTypes.cs` and `WindTypes.cs` in `src/csharp/Atlantis.Engine/`, expose `IGameContext.Lights` and `IGameContext.Wind` in `Interfaces.cs`, and wire zero-allocation steady-state `LiveLightView` / `LiveWindView` P/Invoke wrappers in `GameHost.cs`.

4. **M4 — Unit, Reflection, Managed, Fatal-VVL GPU, Golden & Performance Verification (R6):**
   - Add `tests/runtime/light_host_tests.cpp`, `tests/runtime/wind_host_tests.cpp`, and `tests/runtime/dynamic_light_and_wind_gpu_tests.cpp` (Forward IBL + Deferred spot/point parity, live atmosphere override, hardware-instanced wind sway + CSM shadow lockstep with `VVL = 0`).
   - Add C ABI v1.20 tests in `tests/runtime/capi/runtime_capi_tests.cpp` and managed zero-alloc tests in `tests/csharp/Atlantis.Engine.Tests/`.
   - Run affected CTests, `atlantis_image_regression_gpu_tests` (`0` golden diffs), `dotnet test`, and `--gate --applies` / performance verification; update `docs/specs/README.md`.

## Files / Modules Touched (expected)

| File / Module | Change | Maps to |
|---|---|---|
| `docs/specs/0299-dynamic-local-lights-and-vegetation-wind.md`, `docs/plans/0299-dynamic-local-lights-and-vegetation-wind.md`, `docs/adr/0334-dynamic-local-lights-camera-ubo-tail-and-instanced-vegetation-wind.md`, `docs/specs/README.md` | Governance spec, plan, ADR, and spec index row | Governance |
| `shaders/common/{local_light_spot.slang,vegetation_wind.slang}` | Shared spot-cone f16 unpack/attenuation and root-anchored wind sway helpers | R1, R3 |
| `shaders/deferred_opaque_probe/{camera.slang,resolve.slang,write.slang,record_vertex.slang}`, `shaders/instanced/{instanced_geometry.slang,instanced_shadow.slang}`, `shaders/pbr_*/*.slang`, `shaders/lit_textured/lit_textured.slang` | `CameraUniform` tail (`14,704` B), spot-cone evaluation, `PbrPushConstants` (`128` B) & instanced wind sway | R1, R3 |
| `src/renderer/include/atlantis/renderer/{draw_item.h,renderer.h}`, `src/renderer/src/{pbr_push_constants.h,renderer.cpp}` | `DrawItem` wind fields, `PbrPushConstants` 128 B layout, `FrameWindParams`, instanced shadow wind routing | R3 |
| `src/runtime/include/atlantis/runtime/{scene_extraction.h,light_host.h,wind_host.h,runtime_application.h}`, `src/runtime/src/{scene_extraction.cpp,light_host.cpp,wind_host.cpp,runtime_application.cpp,frame_capture.cpp,mesh_preview.cpp}`, `src/runtime/CMakeLists.txt` | `LocalLightSpotData`, `VegetationWindData`, `DynamicLightHost`, `WindHost`, frame merge & UBO upload | R1, R2, R3 |
| `src/runtime/capi/include/atlantis/runtime_capi/atlantis_runtime_capi.h`, `src/runtime/capi/src/runtime_capi.cpp` | C ABI v1.20 structs and 5 additive exports | R4 |
| `src/csharp/Atlantis.Engine/{LightTypes.cs,WindTypes.cs,Interfaces.cs,GameHost.cs}` | Managed `ILightView`, `IWindView`, `Headless*View`, and 0-alloc P/Invoke wrappers | R5 |
| `tests/runtime/{light_host_tests.cpp,wind_host_tests.cpp,dynamic_light_and_wind_gpu_tests.cpp,pbr_reflection_cross_check_tests.cpp}`, `tests/runtime/capi/runtime_capi_tests.cpp`, `tests/runtime/CMakeLists.txt`, `tests/csharp/Atlantis.Engine.Tests/` | CPU unit, live `slangc` reflection, C ABI v1.20, managed 0-alloc, and Fatal-VVL GPU verification | R6 |

## Sequencing & Dependencies

`M1 (CameraUniform Tail + Shared Shaders + Reflection)` → `M2 (DynamicLightHost + WindHost + Renderer/Runtime Merge)` → `M3 (C ABI v1.20 + Atlantis.Engine)` → `M4 (Unit + Reflection + Managed + Fatal-VVL GPU + Goldens + Gate)`.

## Verification Checklist

- [x] `R1`: `atlantis_shader_system_tests` (**2,372 assertions in 53 test cases PASSED**) + `atlantis_runtime_tests "[reflection],[scene_extraction]"` (`pbr_reflection_cross_check_tests` + `scene_extraction_tests`) verifies live `slangc` offsets (`LocalLightSpotData = 13648`, `VegetationWindData = 14672`, `CameraUniform = 14704`, `PbrPushConstants = 128`), `kCameraUniformBufferSizeBytes + 16 <= 16384`, and `0` added shader variants (`git diff origin/main -- shaders/CMakeLists.txt` adds `0` `atlantis_declare_*` targets).
- [x] `R2`: `atlantis_runtime_tests "[spec0289],[reflection],[scene_extraction],[lod_host],[decal_host],[material_realization],[environment_realization],[scene_switch],[animation],[diffuse_gi]"` — **20,871 assertions in 108 test cases PASSED** (`light_host_tests` passes atomic validation refusals, deterministic 64-light priority + nearest-camera + submission-index truncation, `packSpotConeHalf2` half-float round-trip, atmosphere override merge onto existing & 0-sun scenes, and `clearAll()`).
- [x] `R3`: `wind_host_tests` passes `GlobalWindState`/`MeshWindProfile` validation, normalization, `MeshLodGroup` inheritance via `LodHost::findBaseMeshForLevel`, and CRUD; `atlantis_renderer_tests` — **4,828 assertions in 75 test cases PASSED**; GPU wind tests verify crown displacement, `0.0 px` root drift (`localPos.y <= heightAnchor`), 4-cascade CSM shadow lockstep, and preserved `2` main-pass draws (`4` submitted items: 1 ground + 1 instanced 3-tree batch) across both Forward IBL and Deferred (`VVL = 0`).
- [x] `R4`: `ctest -C Release -R "C11 header|C ABI|runtime_capi"` — **9/9 PASSED** under `ATLANTIS_VULKAN_VALIDATION_FATAL=1` (C11 `1.20.0` header/size/offset/linkage parity, `struct_size` rejection, VFX v1.19 + all 5 new Lights/Wind v1.20 exports + live PNG capture + backwards-compatible v1.18 Deferred paths + `atlantis_doctor` ABI `1.20.` probe; `atlantis_project_model_tests` **206 assertions in 9 test cases PASSED**).
- [x] `R5`: `ctest -C Release -R "^csharp: (rules|component layout c11|vfx-.*|engine (fixed-step|game-module|actions-replay|render-diagnostics|render-options|lights-and-wind|vfx-headless|save-scene-headless|live-lights-and-wind))$"` — **15/15 PASSED** (`check_csharp_rules.cmake` clean, zero NuGet, interop quarantined; `vfx-*` & `vfx-headless` clean; `lights-and-wind` headless AND `live-lights-and-wind` live Vulkan P/Invoke both measured **0 B** steady-state managed allocation across 120 frames).
- [x] `R6`:
  - `ctest -C Release -R "Spec 0289 GPU"` under `ATLANTIS_VULKAN_VALIDATION_FATAL=1`: **4/4 PASSED** (`VVL = 0`) across Forward IBL and Deferred.
  - `atlantis_vulkan_backend_gpu_tests` (`[instancing],[skinning],[projected_decal],[water_surface],[mesh_lod],[csm],[deferred],[diffuse_gi],*ProbeSurfel*,*VFX*`) under Fatal-VVL: **291,825 assertions in 28 test cases PASSED** (`VVL = 0`).
  - `atlantis_image_regression_gpu_tests` under `ATLANTIS_VULKAN_VALIDATION_FATAL=1`: **219,923 assertions in 165 test cases PASSED (`0` golden diffs, `VVL = 0`)**.
  - Performance gate: pre-merge conformant `build-prof\src\runtime\Release\atlantis_runtime.exe --gate --json` (`602af55b`, `PROFILING=ON`, `TRACY=OFF`, `power: mains`, `pin: logical_processor_7`) returned `verdict: "incomparable"` (`exit_code: 5`, no committed baseline matches host driver `2.0.424` / Vulkan `1.4.367`); live 1080p Bistro `--benchmark` telemetry snapshot recorded `cpu_active_ms p50 = 1.72 ms`, `gpu_busy_ms p50 = 8.25 ms`, `draw_calls = 921`, `upload_bytes = 0`, `uniform_write_bytes = 14,832 B` (`+1,056 B` expected additive `CameraUniform` tail).

### Routine File-List Adjustments Recorded During Implementation

- `shaders/lit_textured/lit_textured.slang` was intentionally left at its 2,224-byte `CameraUniform` prefix per Plan 0043 Q6 / Plan 0061 (`pbr_reflection_cross_check_tests` asserts `lit_textured` ends at byte `2,224`).
- `shaders/common/local_light_spot.slang` decodes packed IEEE-754 half-floats with pure 32-bit bit manipulation (`unpackHalf16ToFloat`) rather than `f16tof32()` so compiled SPIR-V never declares optional `Capability Int16` (preserving Vulkan 1.0 desktop + Android portability and Fatal-VVL cleanliness).
- Additional touched files within approved scope (no contract/architecture change): `shaders/diffuse_gi/light_surfaces.comp.slang` (`CameraUniform` tail parity), `src/tools/shader_compiler/compile_and_validate.cpp` (`128 B` push-constant validation update), `src/renderer/include/atlantis/renderer/scene_render_pipeline.h`, `src/renderer/src/{deferred_frame.cpp,scene_render_pipeline.cpp,view_effects.cpp}` (instanced/deferred wind plumbing & `kInstancedWindEnabled` vertex specialization constant), `src/runtime/include/atlantis/runtime/lod_host.h` + `src/runtime/src/lod_host.cpp` (`findBaseMeshForLevel` for `WindHost` LOD inheritance), `src/runtime/src/material_realization.cpp` (`PbrPushConstants` 128 B pipeline layout), `tests/vulkan_backend/*_gpu_tests.cpp` and `tests/image_regression/vfx_regression_gpu_tests.cpp` (updating local `kCameraUniformBytes`/`pushConstantSizeBytes` fixtures), `tests/renderer/draw_order_tests.cpp`, `tests/runtime/scene_extraction_tests.cpp`, `tests/runtime/capi/capi_header_c11_test.c`, `tests/tools/project_model/project_model_tests.cpp` (`atlantis_doctor` ABI `1.20.` probe), and `tests/csharp/CMakeLists.txt`.

## Rollback Plan

Revert the PR commit(s): `CameraUniform` returns to `13,648` B, `PbrPushConstants` returns to `112` B, C ABI returns to `1.19.0`, and zero persisted `.ascene`/`.amaterial`/`.amesh` asset formats are affected.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). Deltas: none.
