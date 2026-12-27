# Spec 0343: Android `arm64-v8a` Lightweight Forward `ProbeWorld` GI (`Low` Near-Only) & `-Werror` Cleanup (Wave 15C)

- **Status:** Approved
- **Date:** 2026-12-27
- **Author:** AI Agent
- **Joint Human Review:** Approved (owner, 2026-12-27; joint Spec 0343 + ADR 0377 + Plan 0343 sign-off authorizing implementation through verification and review-ready PR)
- **Related:** [ADR 0377](../adr/0377-android-lightweight-probe-world-gi-and-shader-packaging.md), [Plan 0343](../plans/0343-android-lightweight-probe-world-gi.md), [Spec 0325](0325-water-and-transparent-surface-gi.md), [Spec 0338](0338-gi-quality-tiers.md), [Spec 0340](0340-incremental-dynamic-surface-cache-and-emissive-gi.md), [Spec 0342](0342-area-lights-emissive-cards-and-surfel-bent-normal.md)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Problem

Real-time diffuse GI in Atlantis (`Off / Low / Medium / High`, [Spec 0338](0338-gi-quality-tiers.md)) is currently restricted to desktop `RenderPath::Deferred` (`ATLANTIS_DEFERRED_FRAME`) and explicitly refused on `RenderPath::Forward` and Android (`arm64-v8a`). Enabling the desktop Deferred G-buffer pipeline on mobile TBDR GPUs (Adreno/Mali) would add `~50 MiB` of MRT VRAM and heavy tile-memory bandwidth overhead. Meanwhile, two pre-existing Clang `-Werror` errors (`water_host.cpp:467`, `authoring_session.cpp:1197`) prevent a clean full-tree `build-android` build.

## Goals

1. **Zero-G-Buffer Mobile Forward `ProbeWorld` GI (`R1`):** Run `GiQualityTier::Low` (Near-only `ProbeWorld`, `FarCascade = Off`, `Surfels = Off`, `SpecularGI = Off`) directly inside Atlantis's native Forward HDR pass using a mobile-sized `WorldProbeGridConfig::mobileLocal64()` (`~2.82 MiB` GPU VRAM, `0 B` G-buffer overhead, `+0` new shaders in the repo).
2. **Android Shader Packaging & Capability Soft-Fallback (`R2`):** Package the `3` existing `ProbeWorld` compute SPIR-Vs and `20` existing `deferred/probe_gi/*` Forward PBR fragment variants in the `"android"` manifest group (`android/app/build.gradle` + `extractShaderManifest`), with clean automatic fallback to legacy Forward SH IBL if compute or `maxPerStageDescriptorStorageBuffers < 9` is unavailable.
3. **Cross-Platform Forward `Low` Admission & Live Switching (`R3`):** Admit `GiQualityTier::Low` (and explicit `DiffuseGiMode::ProbeWorld` with `SpecularGiMode::Off`) on `RenderPath::Forward` across Android, Windows, and Linux (`Renderer`, `RuntimeApplication`, `cli`, `atlantis_runtime_capi` `v1.32`, `Atlantis.Engine`), keeping `Medium`/`High` strictly Deferred-only and Desktop Deferred `Off..High` bit-identical.
4. **Full-Tree Android `arm64-v8a` Clang `-Werror` Cleanliness (`R4`):** Resolve the two pre-existing Android Clang `-Werror` build errors so the entire `build-android` target graph (`127/127`, including `libatlantis_runtime_android.so` and `libatlantis_runtime_capi.so`) compiles with `0` warnings and `0` errors.

## Non-Goals

- Enabling Deferred G-buffers (`ATLANTIS_DEFERRED_FRAME`), `ProbeSurfel`, `ProbeHybrid`, Far Cascade, or Hybrid `SpecularGi` on Android or Forward.
- Adding new SPIR-V files to the repository or bumping `ATLANTIS_CAPI_VERSION_MINOR` (stays `v1.32`).
- Enabling `GiQualityTier::Low` by default in `android_main.cpp` (default stays `Off`; apps opt in via `GameHostOptions.GiQualityTier = GiQualityTier.Low` or live `SetGiQualityTier(GiQualityTier.Low)`).
- Changing `Atlantis.Editor` Desktop UI/CLI validation (Desktop Editor keeps its existing Deferred-oriented GI Quality workflow).

## Requirements

### R1 — Mobile `WorldProbeGridConfig::mobileLocal64()` & Forward `ProbeWorld` Renderer Path

- Add `WorldProbeGridConfig::mobileLocal64()` in `src/renderer/include/atlantis/renderer/diffuse_gi.h`:
  - `gridDims = {12, 6, 12}` (`864` probes), `spacing = 1.0f`, `volumeHalfExtents = {6.0f, 3.0f, 6.0f}` (`12 × 6 × 12 m` Near box), `romaResolution = 64U`, `useSurfaceCache = true`, `maxSurfaceRecords = 65536U`, `dMax = 1.5f`, `normalBias = 0.12f`, `viewBias = 0.06f` (`<= 3.0 MiB` total GPU VRAM; exact `~2.82 MiB`).
- Extend `ProbeWorldGiResources::prepare(...)` with `bool forwardOnly = false`: when `forwardOnly == true`, skip loading `deferred/resolve_gi_*` (requires only `diffuse_gi/roma_rotate`, `diffuse_gi/light_surfaces`, `diffuse_gi/world_probe_update_scene`, and `maxPerStageDescriptorStorageBuffers >= 9`, `maxPerStageDescriptorSampledImages >= 2`).
- Extend `SceneRenderView` with `ProbeWorldGiResources forwardProbeWorld`, `BlendGiPipelineCache forwardProbeGiPipelines`, and `std::vector<rhi::Pipeline*> forwardProbeGiDraws` (`0 B` allocated when Forward GI is `Off` or Deferred is active).
- In `SceneRenderPipeline::buildMaterialVariantPipeline()`: fix `.depthWriteEnabled` for `request.transparentProbeGi` so opaque and alpha-mask `PbrDirectLit` materials write depth (`!transparentBlend && !request.planarReceiver`), while `MaterialAlphaMode::Blend` keeps `depthWriteEnabled = false`, `PremultipliedAlpha`, and `CullMode::Back`.
- In `SceneRenderPipeline::prepareLiveView()`: when `!deferredActive && effects.diffuseGiMode == DiffuseGiMode::ProbeWorld && input.diffuseGiSurfaceCache != nullptr`, prepare `view.forwardProbeWorld` (`forwardOnly = true`, `farCfg = nullptr`, `enableScreenProbe = false`, `enableSurfel = false`, `staggeredStride = 6U`), perform Near Surface Cache upload (including Wave 15A incremental column splice) + `writeAreaLights()` (Wave 15B indirect GI in `light_surfaces`) + `writeParams()`, and lazily cache `deferred/probe_gi/*` pipelines for all non-skinned, non-instanced, non-planar-receiver `PbrDirectLit` draw items (opaque, alpha-mask, and alpha-blend); non-`PbrDirectLit`, skinned, and instanced draw items cleanly retain their standard Forward pipelines.
- In `Renderer::drawFrame()`: execute the existing RenderGraph Near-only `ProbeWorld` compute passes (`nearUpload`, `romaRotate`, `lightSurfaces`, `worldProbeUpdate`) for `forwardProbeWorldGi` when `!opaqueProbe`, declare `builder.reads(mainPass, *pwCurrProbeRes, FragmentStorageRead)`, and draw items with a cached Forward Probe GI pipeline via `BlendProbeGiBinding` (`b10 = paramsBuffer`, `b11 = currProbeBuffer`) — zero ad hoc GPU work outside the RenderGraph.

### R2 — Android Shader Manifest Packaging & Runtime Loading

- In `shaders/CMakeLists.txt`: add `android` to `GROUPS` on:
  - `3` existing compute shaders: `diffuse_gi/roma_rotate`, `diffuse_gi/light_surfaces`, `diffuse_gi/world_probe_update_scene`.
  - `20` existing `deferred/probe_gi/*` and `deferred/probe_gi/local_shadow/*` Forward PBR fragment variants (all share existing Android vertex SPIR-Vs; `+0` new repo shaders, `0` G-buffer/resolve/motion shaders).
- In `android/app/build.gradle` (`packageAtlantisAssets`) and `src/runtime/android/asset_extraction.cpp` (`extractShaderManifest`): package and extract `computeEntries` belonging to group `"android"` (`computeSpirv`, `computeReflection`) alongside graphics `entries`.
- In `src/runtime/src/bootstrap_config.cpp` (`populateShaderArtifactTable`): load `deferred/probe_gi/*` entries even when `!deferredAllowed` (verifying files exist on disk), while continuing to exclude all Deferred G-buffer/resolve/motion shaders when `!deferredAllowed`.

### R3 — Runtime, CLI, C ABI `v1.32` & `Atlantis.Engine` Forward `Low` Admission

- **Grid Preset Selection:** In `DiffuseGiVoxelizer` / `RuntimeApplication`, select `WorldProbeGridConfig::mobileLocal64()` (`farCascade = false`) when `renderPath == RenderPath::Forward` or `#if defined(__ANDROID__)`; Desktop Deferred `Low..High` keeps existing `bistroLocal128`/`96` + `bistroFar64` presets unchanged.
- **`RuntimeApplication::setGiQualityTier(GiQualityTier)`:** Admit `Off` and `Low` on both `Forward` and `Deferred` (including Android); refuse `Medium`/`High` unless `Deferred && !__ANDROID__`. Live `Off <-> Low` transitions on Forward lazily initialize `diffuseGiSurfaceCache_` / `diffuseGiVoxelCache_` cleanly and retire GPU buffers to `0 B` on `Off`.
- **CLI (`src/runtime/cli.cpp`):** Allow `--gi-quality low` and `--diffuse-gi probe-world` (with `--specular-gi off`) on `--render-path forward` as well as `deferred`; continue rejecting `medium`/`high`/`probe-hybrid`/`probe-surfel`/`specular-gi hybrid` on `forward`.
- **C ABI (`v1.32`, zero ABI bump):** `createRuntimeInternal()` allows `ATLANTIS_GI_QUALITY_LOW` (and `ATLANTIS_DIFFUSE_GI_PROBE_WORLD` with `SPECULAR_GI_OFF`) on `ATLANTIS_RENDER_PATH_FORWARD`; continues rejecting `MEDIUM`/`HIGH`/`PROBE_HYBRID`/`PROBE_SURFEL`/`SPECULAR_GI_HYBRID` on `FORWARD` (`ATLANTIS_RESULT_INVALID_ARGUMENT`). `atlantis_rt_set_gi_quality_tier` allows `OFF`/`LOW` on Forward/Android and returns `ATLANTIS_RESULT_REFUSED` for `MEDIUM`/`HIGH`.
- **`Atlantis.Engine` (`GameHost.cs`):** Update `GameHost.Run()` validation to match C ABI (`Low` / `ProbeWorld` allowed on `RenderPath.Forward` and `RenderPath.Default`; `Medium`/`High`/`ProbeHybrid`/`ProbeSurfel`/`SpecularGiMode.Hybrid` require `RenderPath.Deferred`).

### R4 — Full-Tree Android Clang `-Werror` Cleanup & Zero-Regression Discipline

- Fix `src/runtime/src/water_host.cpp:467` (`(void)debugName;`) and `src/authoring/src/authoring_session.cpp:1197` (explicit `.lens = {}` in `DecodedCamera` designated initializer).
- Repo-wide shader manifest ceilings remain strictly unchanged (`<= 66` VS, `<= 272` Gfx, `<= 19` CS); Android group contains `87` graphics entries (`67` base + `20` `deferred/probe_gi/*`, zero other `deferred/` or `diagnostic/` entries) and `3` compute entries (`roma_rotate`, `light_surfaces`, `world_probe_update_scene`).
- Static Desktop Deferred Bistro `1920×1080` (`Off / Low / Medium / High`) and Forward `Off` retain zero performance and VRAM regression (`0 B` Forward GI allocation when `Off`).

## Architectural Impact

- **ADR required:** [ADR 0377](../adr/0377-android-lightweight-probe-world-gi-and-shader-packaging.md).
- **Module boundaries:** Preserved (`Renderer` stays platform/window-agnostic and submits all Forward `ProbeWorld` compute work through the RenderGraph; `Runtime` selects `mobileLocal64()` on Forward/Android; `C API` stays thin over `RuntimeApplication` with no ABI version bump; `Atlantis.Engine` stays P/Invoke-only).
- **Android / Linux / Windows:** All three platforms share the exact same Forward `ProbeWorld` GI execution path, making mobile GI continuously verifiable on Windows GPU + Fatal-VVL and Linux Lavapipe CI.

## Acceptance Criteria

1. **Shader manifest & Android build:** `shader_system` tests pass (`<= 66` VS, `<= 272` Gfx, `<= 19` CS, Android `87` graphics / `3` compute); full `cmake --build build-android` (`127/127`, including `libatlantis_runtime_android.so` & `libatlantis_runtime_capi.so`) builds with **0 warnings / 0 errors**.
2. **Unit & C# tests:** `renderer` (`mobileLocal64()` budget `<= 3.0 MiB`), `runtime` (`cli_tests` Forward `low` admitted / `medium`/`high` rejected, `[diffuse_gi]`), `runtime_capi` C11 header check, and `Atlantis.Engine.Tests` (`render-options` + `csharp: rules`) pass.
3. **GPU & Debug Fatal-VVL tests:**
   - Dedicated Forward `ProbeWorld` GPU test (`vulkan_backend`) verifying `mobileLocal64()` (`<= 3.0 MiB`), opaque + alpha-mask + alpha-blend multi-bounce color bleeding in Forward HDR pass (`deferredActive == false`), depth occlusion correctness (`depthWriteEnabled == true` on opaque), and soft-fallback on missing shaders/compute under Debug Fatal-VVL (`0` errors).
   - Live headless C ABI Forward test (`runtime_capi_tests`) verifying `Forward` + `ATLANTIS_GI_QUALITY_LOW` creation, live `Off <-> Low` switching, `Medium`/`High` refusal (`ATLANTIS_RESULT_REFUSED`), and PNG readback delta under Debug Fatal-VVL (`0` errors).
4. **Full regression & Bistro zero-regression:** `vulkan_backend -L gpu`, `image_regression -L gpu`, and `build-prof` Bistro `1920×1080` Forward `Off` / `Low` + Deferred `Off / Low / Medium / High` pass with zero regression.
