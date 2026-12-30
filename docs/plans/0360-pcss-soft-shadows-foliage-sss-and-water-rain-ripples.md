# Plan 0360: Variable-Penumbra PCSS Soft Shadows, Foliage Backlit SSS & Water Rain Ripples (C ABI v1.44)

- **Spec:** [Spec 0360](../specs/0360-pcss-soft-shadows-foliage-sss-and-water-rain-ripples.md) | **Status:** Approved | **Author:** slmao

## Objective

Implement Spec 0360 (metric PCSS soft directional shadows + two-sided backlit foliage SSS + analytical water raindrop ripples) with `+0` passes, `+0` shaders, `+0 B` UBO/VRAM growth, C ABI `v1.44`, C# `ILightView.SetSurfaceRealism`, Fatal-VVL GPU verification, and live Tidefront V0.10h integration (followed by Tidefront scene polish & final V0.10 HTML deliverable).

## Milestones

1. **Shaders (R1–R2, `+0` VS / `+0` FS / `+0` CS):**
   - `shaders/common/directional_shadow.slang`: add metric PCSS path (`shadowCascadeParams.z > 0`: 8-tap rotated Vogel blocker search + unoccluded `1.0` early-out + metric `blockerDist * lightTan / texelWorld` penumbra + 16-tap IGN-rotated Vogel PCF with RPB) and optional `screenPixel` arg; preserve legacy 5×5 Tent PCF verbatim when `z <= 0`.
   - `shaders/deferred_opaque_probe/resolve.slang` & `shaders/foliage_scatter/foliage_scatter.slang`: pass `position.xy` into `computeShadowFactor` and evaluate two-sided backlit foliage SSS when `isDeferredFoliageClass(payload.a)` and `camera.skyAtmosphere.cloudParams1.w > 1e-4` (plus cloud-shadowed backlit SSS on Forward `foliage_scatter.slang`).
   - `shaders/water_surface/water_surface.slang`: add distance-faded 2-layer jittered Voronoi expanding concentric raindrop ripple normal/roughness/splash evaluation when `rec.planarAndCausticsParams.w > 1e-4`.
2. **Runtime Host & Live/Capture Wiring (R1, R3):**
   - `src/runtime/{include/atlantis/runtime,src}/light_host.{h,cpp}`: add `SurfaceRealismSettings`, `validateSurfaceRealism`, `setSurfaceRealism`/`clearSurfaceRealism`, clear on `clearAll()`, and unit tests in `tests/runtime/light_host_tests.cpp`.
   - `src/runtime/{include/atlantis/runtime,src}/water_host.{h,cpp}`: accept optional `float rainRippleIntensity = 0.0f` in `buildPreparedBatches` / `prepareForFrame` and write `planarAndCausticsParams[3]`; add unit test in `tests/runtime/water_host_tests.cpp`.
   - `src/runtime/{include/atlantis/runtime/runtime_application.h,src/{runtime_application,frame_capture}.cpp}`: inject `shadowSoftnessTan`/`shadowMaxPenumbraTexels` into `cascadeData.params[2..3]`, `foliageTranslucency` into `skyAtmosphereData.cloudParams1[3]`, `waterRainIntensity` into `waterHost_.prepareForFrame(...)`, and mix active realism fields into `temporalContent(...)`.
3. **C ABI `v1.44`, C# `Atlantis.Engine` & Full Verification (R3):**
   - Bump `ATLANTIS_CAPI_VERSION_MINOR = 44u`, add `AtlantisSurfaceRealismV1` (`24 B`) and `atlantis_rt_{set,clear}_surface_realism` (`atlantis_runtime_capi.h`, `runtime_capi.cpp`, `capi_header_c11_test.c`, `runtime_capi_tests.cpp`, `project_model_tests.cpp` `1.44.`).
   - Add C# `SurfaceRealismSettings` (`.Off`, `.ClearDay`, `.GoldenDusk`, `.StormRain`), `ILightView`, `EmptyLightView`, `HeadlessLightView`, `GameHost`, `Native*` (`SupportsSurfaceRealism => _abiMinor >= 44u`, `0 B` alloc), and `Atlantis.Engine.Tests` `surface-realism`.
   - Add Fatal-VVL GPU test `tests/vulkan_backend/surface_realism_gpu_tests.cpp` (off-identity, PCSS contact-hardening vs elevated-occluder penumbra softening, backlit foliage SSS vs non-foliage invariance, animated water rain ripples across time, clean clear); verify `169/169` image regressions bit-identical and stage `v1.44.0` Windows SDK.
4. **Tidefront V0.10h Integration, Scene Polish & PR:**
   - Wire `CreateSurfaceRealismSettings(AtmospherePreset)` into `D:\Tidefront\EstuaryModule.cs` + self-test #34 (`0 B` alloc), verify Dusk/Storm/Noon screenshots under Fatal VVL, and open PR on `slmao/Atlantis`. (After PR merge, execute Tidefront scene art polish + final 12-shot / 240s tide HTML review deliverable.)

## Files Touched (expected)

- `shaders/{common/directional_shadow.slang,deferred_opaque_probe/resolve.slang,foliage_scatter/foliage_scatter.slang,water_surface/water_surface.slang}`
- `src/runtime/{include/atlantis/runtime/{light_host,water_host,runtime_application}.h,src/{light_host,water_host,runtime_application,frame_capture}.cpp}`
- `src/runtime/capi/{include/atlantis/runtime_capi/atlantis_runtime_capi.h,src/runtime_capi.cpp}`
- `src/csharp/Atlantis.Engine/{LightTypes.cs,GameHost.cs,Native/{NativeMethods,NativeTypes,NativeRuntimeBridge}.cs}`
- `tests/{runtime,runtime/capi,tools/project_model,vulkan_backend,csharp}/`

## Sequencing & Dependencies

M1 → M2 → M3 → M4 (Shaders → Runtime `DynamicLightHost`/`WaterHost` wiring → C ABI `v1.44` + C# + Fatal-VVL GPU/golden verification → Tidefront V0.10h visual verification & PR).

## Verification Checklist

- [ ] `spirv-val --target-env vulkan1.0` & `atlantis_shader_system_tests` pass (`+0` shaders, Android `89/3` unchanged).
- [ ] Unit tests pass: `light_host_tests`, `water_host_tests`, C11 `v1.44`, `project_model` `1.44.`, C# `surface-realism` (`0 B` alloc) & `csharp: rules`.
- [ ] Fatal-VVL GPU tests (`surface_realism_gpu_tests.cpp`): off-identity, PCSS near-vs-far penumbra gradient, backlit foliage SSS boost & non-foliage invariance, animated water rain ripples, and exact clear (`0` VVL errors).
- [ ] All `169/169` `atlantis_image_regression_gpu_tests` bit-identical; `git diff --check` and docs relative links clean.
- [ ] Live Tidefront V0.10h Dusk/Storm/Noon screenshots (PCSS soft shadows, backlit canopies/grass, Storm rain ripples) verified under Fatal VVL (`0` errors) and 34/34 self-tests (`0 B` alloc).

## Rollback & DoD

Revert cleanly (strictly additive; `0` passes, `0` new shaders, `0 B` UBO/VRAM growth, exact early-out when all 4 floats are `0.0`; C ABI `v1.13`–`v1.41` untouched). Follows [definition-of-done.md](../process/definition-of-done.md).
