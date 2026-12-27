# Plan 0335: Specular GI Variance-Guided SVGF Denoiser & Dynamic Light/Emissive Linkage (Wave 14A)

- **Spec:** [Spec 0335](../specs/0335-specular-gi-svgf-denoiser-and-dynamic-emissive-linkage.md)
- **ADR:** [ADR 0369](../adr/0369-specular-gi-lds-pair-packed-variance-and-two-pass-atrous.md)
- **Status:** Approved
- **Author:** AI Agent
- **Joint Human Review:** Approved by human reviewer (2026-12-27, authorizing implementation through verification and PR)

## Milestones

1. **M1 — Variance Buffers, Push Constants & Dynamic Lighting Hold (`Renderer`):**
   - Extend `SpecularGiResources` (`diffuse_gi.h`, `specular_gi.cpp`) with `varianceBuffers[0..1]` (`ceil(halfW/2)*halfH*4` B), `SpecularFilterPush` (`16 B`), `dynamicLightingFramesLeft` hold for `DiffuseGiLightingChange::Continuous`, and `kSpecFlagDynamicLighting` (`1u << 7u`).
   - Update `estimateSpecularGiBudgetBytes()` (`<= 30 MiB` @ 1080p) and pipeline binding counts (`specular_gi_trace` 19 bindings, `specular_gi_filter` 7 bindings + 16 B push constant).
   - Wire emissive/surface-cache `uploadedRevision` changes on same `sceneGeneration` into `Continuous` dynamic lighting pulse for `ProbeWorldGiResources` and `SpecularGiResources` in `scene_render_pipeline.cpp`.
2. **M2 — Shaders (`SVGF Variance`, `Bilinear Reproj`, `2-Pass A-Trous`, `light_surfaces` Early-Out):**
   - Update `specular_gi_common.slang` (`kSpecFlagDynamicLighting`, `SpecularFilterPush`, pair-pack/unpack helpers).
   - Update `specular_gi_trace.comp.slang` (bindings 17/18 variance buffers, 2×2 bilinear disocclusion-aware history fetch, Welford EMA variance + 8×8 LDS pair-pack store, `kSpecFlagDynamicLighting` fast adaptation).
   - Update `specular_gi_filter.comp.slang` (bindings 5/6 variance buffers, `SpecularFilterPush`, Pass 0 stride-1 + 3×3 variance blur, Pass 1 stride-2 with mirror/low-variance early-out).
   - Update `light_surfaces.comp.slang` (squared-distance range early-out before `sqrt`, spot early-out before shadow fetch).
   - Update `shaders/CMakeLists.txt` reflection bindings and `tests/shader_system/shader_manifest_tests.cpp` (`0` new shaders).
3. **M3 — RenderGraph 2-Pass Wiring (`renderer.cpp`):**
   - Bind `prevVarianceBuffer` / `currVarianceBuffer` in `specular_gi_trace`, record `specular_gi_filter_0` (`currSpec+currVar -> prevSpec+prevVar`, `stepSize=1`) and `specular_gi_filter_1` (`prevSpec+prevVar -> filteredSpec`, `stepSize=2`), with 1-pass fallback if `prevSpec == nullptr`.
4. **M4 — Tests & Full Verification Gates:**
   - Unit tests (`tests/renderer/diffuse_gi_tests.cpp`): 1080p budget `<= 30 MiB`, `Continuous` hold decay.
   - GPU tests (`tests/vulkan_backend/specular_gi_gpu_tests.cpp`): rough-glossy variance reduction + sharp mirror preservation + `Continuous` light hue convergence + emissive revision pulse.
   - Full Release suites, `168/168` golden regressions, Debug Fatal-VVL (`0` errors), Android `arm64-v8a` Clang `-Werror`, SPIR-V 1.0 purity, and Bistro `1920×1080` `build-prof` perf gate (`gpu_span` delta `<= +0.15 ms`).

## Files / Modules Touched

- **Docs:** `docs/specs/0335-...md`, `docs/adr/0369-...md`, `docs/plans/0335-...md`
- **Shaders & Manifest:** `shaders/diffuse_gi/specular_gi_common.slang`, `specular_gi_trace.comp.slang`, `specular_gi_filter.comp.slang`, `light_surfaces.comp.slang`, `shaders/CMakeLists.txt`
- **Renderer:** `src/renderer/include/atlantis/renderer/diffuse_gi.h`, `src/renderer/src/specular_gi.cpp`, `src/renderer/src/scene_render_pipeline.cpp`, `src/renderer/src/renderer.cpp`
- **Tests:** `tests/shader_system/shader_manifest_tests.cpp`, `tests/renderer/diffuse_gi_tests.cpp`, `tests/vulkan_backend/specular_gi_gpu_tests.cpp`

## Verification Checklist

- [ ] Unit tests: `tests/renderer` (`estimateSpecularGiBudgetBytes <= 30 MiB`, dynamic hold) & `tests/shader_system` (`0` new shaders, Android `65/0`).
- [ ] SPIR-V 1.0 purity: `spirv-val --target-env vulkan1.0` pure `OpCapability Shader`.
- [ ] GPU tests: `tests/vulkan_backend -L gpu` (including new SVGF variance, `Continuous` light convergence, and emissive revision checks).
- [ ] Image regression: `tests/image_regression -L gpu` `168/168` pass (`0` regressions).
- [ ] Debug Fatal-VVL (`ATLANTIS_VVL_FATAL=1`): `0` errors across `[specular_gi]`, `[motion_vectors]`, `[surfel]`, `runtime/capi`.
- [ ] Android `arm64-v8a` Clang `-Werror` clean build + Bistro `1080p` `build-prof` `gpu_span` delta `<= +0.15 ms`.
