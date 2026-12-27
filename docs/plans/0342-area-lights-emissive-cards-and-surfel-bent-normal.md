# Plan 0342: Local Area Lights, Emissive Cards & Surfel Bent Normal Fine Contact Occlusion (Wave 15B)

- **Spec:** [Spec 0342](../specs/0342-area-lights-emissive-cards-and-surfel-bent-normal.md)
- **ADR:** [ADR 0376](../adr/0376-analytic-area-lights-emissive-cards-and-surfel-bent-normal.md)
- **Status:** Approved
- **Date:** 2026-12-27
- **Joint Human Review:** Approved (owner, 2026-12-27; joint Spec 0342 + ADR 0376 + Plan 0342 sign-off authorizing implementation through verification and review-ready PR; renumbered from 0341/0375/v1.31 after PR #766 merged on `main`)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Goal

Implement zero-VRAM Surfel Bent Normal fine contact occlusion, up to `16` analytical rectangular Local Area Lights (`DeferredResolve` + `light_surfaces`), pure GI Emissive Card injection via Wave 15A's incremental Surface Cache, and C ABI `v1.32` / `Atlantis.Engine` bindings (`+0` shaders, `<= 2.5 KiB` VRAM).

## Milestones

1. **M1 — Surfel Bent Normal & Contact Occlusion (`+0` Rays, `+0 B` VRAM; Spec R1; ADR D1):**
   - Add 8+8-bit octahedral bent normal + 8-bit `bentAo` + 8-bit `safeOriginConf` pack/unpack helpers in `shaders/diffuse_gi/surfel_common.slang`.
   - Update `surfel_spawn.comp.slang` and `surfel_maintain.comp.slang` (preserving bent bits on `safeOriginConf` update and rotating `bentN` on moving dynamic bodies).
   - Compute and EMA-integrate `(bentN, bentAo)` from existing ROMA-2Z / cosine BOM-DDA rays in `surfel_light.comp.slang` (unity on `constOverride >= 0`).
   - Output blended `(outBentNormal, outBentAo)` from `evaluateSurfelIrradiance()` and apply diffuse multi-bounce contact AO, normal-map cavity alignment, and specular IBL crevice suppression in `shaders/deferred_opaque_probe/resolve.slang`.
2. **M2 — Analytical Area Lights & `paramsBuffer` Tail (Spec R2; ADR D2):**
   - Add `shaders/common/local_light_area.slang` (64 B `AreaLightGpu`, `loadAreaLight()` from `paramsBuf[2..7]`, horizon-clipped Arvo diffuse solid angle, Karis MRP glossy specular, range window).
   - Wire area-light evaluation into `shaders/deferred_opaque_probe/resolve.slang` (under `PROBE_DIFFUSE_GI`) and `shaders/diffuse_gi/light_surfaces.comp.slang`; add shader dependency to `shaders/CMakeLists.txt`.
   - Extend `src/renderer/include/atlantis/renderer/diffuse_gi.h`, `src/renderer/include/atlantis/renderer/scene_render_pipeline.h`, and `src/renderer/src/{diffuse_gi,scene_render_pipeline}.cpp` to size `paramsBuffer` / `farParamsBuffer` to `8 × 192 B = 1,536 B`, pack `std::span<const AreaLightGpu>` into `[2..7]`, and stamp `romaInfo.z = count`.
3. **M3 — Runtime Host, Emissive Card Injection, C ABI `v1.32` & `Atlantis.Engine` (Spec R2–R3; ADR D3):**
   - Extend `DynamicLightHost` (`src/runtime/include/atlantis/runtime/light_host.h`, `src/runtime/src/light_host.cpp`) with `AreaLightCommand` validation, orthonormalization, and deterministic priority sorting.
   - Wire `RuntimeApplication` (`runtime_application.{h,cpp}`, `frame_capture.cpp`): forward `AffectDirect`/`AffectGi` area lights into `LiveViewPrepareInput` & `DiffuseGiLightingSnapshot`, and inject pure Emissive Cards (`!affectDirect && affectGi`) as synthetic emissive quads into `syncDynamicDiffuseGi()` (incremental Wave 15A surface-cache path).
   - Bump `ATLANTIS_CAPI_VERSION_MINOR` to `32u` and add `AtlantisAreaLight` (`80 B`) + `atlantis_rt_set_area_lights` in `src/runtime/capi/`.
   - Add `AreaLightFlags`, `AreaLight`, default `ILightView.{SetAreaLights,ClearAreaLights}`, `HeadlessLightView` recording, and selective `_abiMinor >= 32u` P/Invoke gating in `src/csharp/Atlantis.Engine/`.
4. **M4 — Tests & Verification (Spec R4):**
   - Add CPU unit tests (`light_host_tests` / `diffuse_gi_tests` / `diffuse_gi_voxelizer_tests` / `capi_header_c11_test` / `project_model_tests` / `Atlantis.Engine.Tests`).
   - Add GPU & Debug Fatal-VVL tests in `tests/vulkan_backend/{surfel_gi_gpu_tests,specular_gi_gpu_tests}.cpp` (Bent Normal corner occlusion + furnace `< 2%`, analytical Area Light diffuse + glossy MRP + bounce GI, pure Emissive Card incremental GI) and `tests/runtime/capi/runtime_capi_tests.cpp` (C ABI `v1.32` live headless Deferred PNG test).

## Files Touched

| Module | Files |
| --- | --- |
| Shaders | `shaders/common/local_light_area.slang` *(new include)*, `shaders/CMakeLists.txt`, `shaders/diffuse_gi/{roma_common,surfel_common,surfel_spawn.comp,surfel_maintain.comp,surfel_light.comp,light_surfaces.comp}.slang`, `shaders/deferred_opaque_probe/resolve.slang` |
| Renderer | `src/renderer/include/atlantis/renderer/{diffuse_gi,scene_render_pipeline}.h`, `src/renderer/src/{diffuse_gi,scene_render_pipeline}.cpp` |
| Runtime & C ABI | `src/runtime/include/atlantis/runtime/{light_host,runtime_application}.h`, `src/runtime/src/{light_host,runtime_application,frame_capture}.cpp`, `src/runtime/capi/include/atlantis/runtime_capi/atlantis_runtime_capi.h`, `src/runtime/capi/src/runtime_capi.cpp` |
| C# SDK | `src/csharp/Atlantis.Engine/{LightTypes,GameHost}.cs`, `src/csharp/Atlantis.Engine/Native/{NativeTypes,NativeMethods,NativeRuntimeBridge}.cs` |
| Tests | `tests/renderer/diffuse_gi_tests.cpp`, `tests/runtime/{diffuse_gi_voxelizer_tests,light_host_tests}.cpp` *(or existing runtime light test)*, `tests/runtime/capi/{capi_header_c11_test.c,runtime_capi_tests.cpp}`, `tests/vulkan_backend/{surfel_gi_gpu_tests,specular_gi_gpu_tests}.cpp`, `tests/tools/project_model/project_model_tests.cpp`, `tests/csharp/Atlantis.Engine.Tests/Program.cs` |

## Sequencing

`M1` (Surfel Bent Normal + Contact AO) → `M2` (Analytic Area Lights shader + Renderer) → `M3` (Runtime + Emissive Card voxelizer injection + C ABI `v1.32` + `Atlantis.Engine`) → `M4` (Full Release, Debug Fatal-VVL, Android Clang `-Werror`, C#, and Bistro `1920×1080` verification).

## Verification Checklist

- [ ] Shader manifest & SPIR-V: `shader_system` tests pass (`<= 66` VS, `<= 272` Gfx, `<= 19` CS, Android `67/0`); `spirv-val --target-env vulkan1.0` (`OpCapability Shader` only) on all modified shaders.
- [ ] Unit tests: `renderer`, `runtime` (`light_host` + `[diffuse_gi]`), `capi_header_c11_test` (`v1.32`), `project_model_tests` (`1.32.`), `Atlantis.Engine.Tests` (`lights-and-wind` + `render-options` + `csharp: rules`).
- [ ] GPU & Debug Fatal-VVL tests: Surfel Bent Normal contact occlusion + furnace `< 2%`, Area Light diffuse + MRP glossy + indirect bounce, pure Emissive Card incremental GI, `vulkan_backend -L gpu`, `image_regression -L gpu`, `runtime_capi` Release & Debug Fatal-VVL (`0` VVL errors).
- [ ] Android `arm64-v8a` Clang `-Werror` compile of all touched TUs (`0` warnings / `0` errors).
- [ ] `build-prof` Bistro `1920×1080` Deferred static zero-regression (`Low` / `Medium` / `High` `gpu_span p50 <= +0.05 ms`, VRAM delta `<= 2.5 KiB`) + `--gate --applies`.
- [ ] Docs hygiene: `git diff --check = 0`, LF-only, all relative Markdown links valid.
