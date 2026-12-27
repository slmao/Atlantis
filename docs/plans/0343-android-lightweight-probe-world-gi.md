# Plan 0343: Android `arm64-v8a` Lightweight Forward `ProbeWorld` GI (`Low` Near-Only) & `-Werror` Cleanup (Wave 15C)

- **Spec:** [Spec 0343](../specs/0343-android-lightweight-probe-world-gi.md)
- **ADR:** [ADR 0377](../adr/0377-android-lightweight-probe-world-gi-and-shader-packaging.md)
- **Status:** Approved
- **Date:** 2026-12-27
- **Joint Human Review:** Approved (owner, 2026-12-27; joint Spec 0343 + ADR 0377 + Plan 0343 sign-off authorizing implementation through verification and review-ready PR)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Goal

Enable Near-only `ProbeWorld` GI (`GiQualityTier::Low`, `mobileLocal64()`, `~2.82 MiB` VRAM, `+0` new repo shaders) on `RenderPath::Forward` and Android `arm64-v8a`, package the `3` compute + `20` Forward PBR Probe-GI SPIR-Vs for Android, and fix both pre-existing Android Clang `-Werror` build errors so all `127/127` Android targets build cleanly.

## Milestones

1. **M1 — Android `-Werror` Cleanup & Shader Manifest Packaging (Spec R2, R4; ADR D3):**
   - Fix `src/runtime/src/water_host.cpp:467` (`(void)debugName;`) and `src/authoring/src/authoring_session.cpp:1197` (explicit `.lens = {}`).
   - Add `android` group tag to the `3` `ProbeWorld` compute shaders (`roma_rotate`, `light_surfaces`, `world_probe_update_scene`) and `20` `deferred/probe_gi/*` PBR variants in `shaders/CMakeLists.txt`.
   - Extend `android/app/build.gradle` (`packageAtlantisAssets`) and `src/runtime/android/asset_extraction.cpp` (`extractShaderManifest`) to package/extract `"android"` compute entries.
   - Allow `deferred/probe_gi/*` in `src/runtime/src/bootstrap_config.cpp` (`populateShaderArtifactTable`) when `!deferredAllowed`.
2. **M2 — Renderer `mobileLocal64()` & Forward `ProbeWorld` Execution (Spec R1; ADR D1–D2):**
   - Add `WorldProbeGridConfig::mobileLocal64()` (`diffuse_gi.h`) and `bool forwardOnly = false` to `ProbeWorldGiResources::prepare()` (`diffuse_gi.{h,cpp}`).
   - Fix `depthWriteEnabled` for opaque/alpha-mask `transparentProbeGi` pipelines in `SceneRenderPipeline::buildMaterialVariantPipeline()` (`scene_render_pipeline.cpp`).
   - Add `forwardProbeWorld` / `forwardProbeGiPipelines` / `forwardProbeGiDraws` to `SceneRenderView` (`scene_render_pipeline.h`), wire Forward `ProbeWorld` preparation/upload/area-light/pipeline caching in `SceneRenderPipeline::prepareLiveView()` (`scene_render_pipeline.cpp`), and run the shared RenderGraph Near-only `ProbeWorld` compute + Forward Main Pass `BlendProbeGiBinding` path in `Renderer::drawFrame()` (`renderer.{h,cpp}`).
3. **M3 — Runtime, CLI, C ABI `v1.32` & `Atlantis.Engine` Forward `Low` Admission (Spec R3; ADR D1–D2):**
   - Select `WorldProbeGridConfig::mobileLocal64()` (`farCascade = false`) on Forward and `__ANDROID__` in `src/runtime/src/{diffuse_gi_voxelizer,runtime_application}.cpp`; admit `Low` on Forward/Android in `RuntimeApplication::setGiQualityTier()` and `createRuntimeApplication()`.
   - Update `src/runtime/cli.cpp`, `src/runtime/capi/src/runtime_capi.cpp`, and `src/csharp/Atlantis.Engine/GameHost.cs` to admit `Low` / `ProbeWorld` (`SpecularGi::Off`) on `Forward` while still rejecting `Medium` / `High` / `ProbeHybrid` / `ProbeSurfel` / `SpecularGi::Hybrid` on `Forward`.
4. **M4 — Tests & Full-Matrix Verification (Spec R1–R4):**
   - Update `tests/shader_system/shader_manifest_tests.cpp` (`<= 66` VS, `<= 272` Gfx, `<= 19` CS, Android `87` graphics / `3` compute).
   - Add `mobileLocal64()` budget test (`tests/renderer/diffuse_gi_tests.cpp`), Forward `low` admission / `medium|high` refusal tests (`tests/runtime/cli_tests.cpp`, `tests/csharp/Atlantis.Engine.Tests/Program.cs`).
   - Add Forward `ProbeWorld` GPU + Debug Fatal-VVL test (`tests/vulkan_backend/scene_surface_cache_gpu_tests.cpp`) verifying `deferredActive == false`, `mobileLocal64()` (`<= 3.0 MiB`), multi-bounce color bleeding, opaque depth writing, and soft-fallback.
   - Update/extend `tests/runtime/capi/runtime_capi_tests.cpp` to verify Forward headless `Low` live rendering + `Off <-> Low` switching + PNG delta + `Medium`/`High` refusal under Debug Fatal-VVL (`0` errors).
   - Verify full `cmake --build build-android` (`127/127`, `0` warnings / `0` errors), full `vulkan_backend -L gpu`, `image_regression -L gpu`, C# tests, and `build-prof` Bistro `1920×1080` Forward `Off`/`Low` + Deferred `Off..High` zero-regression.

## Files Touched

| Module | Files |
| --- | --- |
| Shaders & Android Packaging | `shaders/CMakeLists.txt`, `android/app/build.gradle`, `src/runtime/android/asset_extraction.cpp` |
| Renderer | `src/renderer/include/atlantis/renderer/{diffuse_gi,renderer,scene_render_pipeline}.h`, `src/renderer/src/{diffuse_gi,renderer,scene_render_pipeline}.cpp` |
| Runtime, Authoring & C ABI | `src/runtime/src/{bootstrap_config,diffuse_gi_voxelizer,runtime_application,water_host}.cpp`, `src/runtime/cli.cpp`, `src/runtime/capi/src/runtime_capi.cpp`, `src/authoring/src/authoring_session.cpp` |
| C# SDK | `src/csharp/Atlantis.Engine/GameHost.cs` |
| Tests | `tests/shader_system/shader_manifest_tests.cpp`, `tests/renderer/diffuse_gi_tests.cpp`, `tests/runtime/cli_tests.cpp`, `tests/runtime/capi/runtime_capi_tests.cpp`, `tests/vulkan_backend/scene_surface_cache_gpu_tests.cpp`, `tests/csharp/Atlantis.Engine.Tests/Program.cs` |

## Sequencing

`M1` (Android `-Werror` cleanup + shader manifest/packaging) → `M2` (`mobileLocal64()` + Forward `ProbeWorld` RenderGraph execution) → `M3` (Runtime/CLI/C ABI/C# Forward `Low` admission) → `M4` (Full Release, Debug Fatal-VVL, full `127/127` Android `arm64-v8a` build, C#, and Bistro `1920×1080` verification).

## Verification Checklist

- [ ] Full Android `arm64-v8a` build (`cmake --build build-android`) passes `127/127` targets (`libatlantis_runtime_android.so` + `libatlantis_runtime_capi.so`) with `0` warnings / `0` errors.
- [ ] `shader_system` tests pass (`<= 66` VS, `<= 272` Gfx, `<= 19` CS; Android `87` graphics / `3` compute; all `3` compute + `20` fragment SPIR-Vs valid `vulkan1.0` `OpCapability Shader`).
- [ ] Unit & C# tests pass (`renderer`, `runtime` CLI + `[diffuse_gi]`, `capi_header_c11_test`, `Atlantis.Engine.Tests` `render-options` + `csharp: rules`).
- [ ] GPU & Debug Fatal-VVL tests pass (Forward `ProbeWorld` `mobileLocal64()` multi-bounce + opaque depth + fallback, `runtime_capi` Forward `Off <-> Low` live PNG & `Medium`/`High` refusal, `vulkan_backend -L gpu`, `image_regression -L gpu`, `0` VVL errors).
- [ ] `build-prof` Bistro `1920×1080` Forward `Off` / `Low` (`~2.82 MiB`) and Deferred `Off / Low / Medium / High` show zero regression + `--gate --applies` reported.
- [ ] Docs hygiene: `git diff --check = 0`, LF-only, all relative Markdown links valid.
