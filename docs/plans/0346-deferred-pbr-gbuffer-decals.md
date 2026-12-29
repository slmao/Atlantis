# Plan 0346: Deferred PBR G-Buffer Decals (DBuffer MRT, Receiver Masks & C ABI v1.35)

- **Spec:** [Spec 0346](../specs/0346-deferred-pbr-gbuffer-decals.md) | **Status:** Approved (slmao, 2026-12-28) | **Author:** slmao

## Objective

Implement Spec 0346 (3-MRT DBuffer Deferred PBR Decals with Albedo/Normal/Roughness/Metallic/AO, `payload.a` receiver masks, `HdrTransientPool` aliasing, C ABI `v1.35`, and `IDecalView.DrawPbr`) with Fatal-VVL GPU verification and live Tidefront V0.10e battlefield ground/industrial detail integration.

## Milestones

1. **RHI, Vulkan Backend & RenderGraph Widening (R1):** Add `ColorBlendMode::PremultipliedAlphaRgbOnly` (`rhi/types.h`, `vulkan_device.cpp`), allow depthless `ThreeHdr` + `PremultipliedAlpha` in `vulkan_device.cpp`, add depthless `CommandList::beginThreeColorRendering(..., Texture* depth, ...)` (`rhi/command_list.h`, `vulkan_command_list.*`), and allow `depth == nullptr` in `render_graph::validateThreeColorPass()` (`render_graph/src/execution.cpp`) with unit test coverage.
2. **Shaders & Manifest (R2):** Extract `shaders/common/decal_shapes.slang`, add `shaders/deferred_opaque_probe/{pbr_decal_accum,pbr_decal_apply_surface,pbr_decal_apply_shading}.slang`, register `deferred/pbr_decal_{accum,apply_surface,apply_shading}` in `shaders/CMakeLists.txt` (`GROUPS windows_deferred runtime`), and update `tests/shader_system/shader_manifest_tests.cpp` (`<= 67` VS, `<= 277` total graphics, `<= 19` CS, Android `88/3` unchanged).
3. **Renderer & Transient Pool Integration (R3):** Add `PbrDecalGpuRecord` (`208 B`), `DeferredPbrDecalBatch`, `DeferredPbrDecalsInput`, and `recordDeferredPbrDecals(...)` in `src/renderer/{include/atlantis/renderer,src}/projected_decals.*`; wire `DeferredDecalsAccum -> DeferredDecalsApplySurface -> DeferredDecalsApplyShading` into `renderer.cpp` + `scene_render_pipeline.{h,cpp}` (`transientPoolSlots[8]`, `resolvedSurfaceRecordIdx`/`resolvedShadingRecordIdx` forwarded to `DeferredResolve`, `AO`, `ProbeGI`, `Surfel`, `SSGI`, `SpecularGI`).
4. **Runtime `DecalHost`, C ABI `v1.35`, C# SDK & Verification (R4):** Extend `DecalHost` (`decal_host.*`) with linear `Rgba8Unorm` uploads, `kMaxTextures = 256`, flat-normal/linear-white defaults, `DeferredPbrDecalCommand` culling/sorting/batching, and lazy GPU prep; forward in `runtime_application.*` + `frame_capture.cpp`; bump `ATLANTIS_CAPI_VERSION_MINOR = 35u` (`atlantis_rt_decal_upload_texture_rgba8_ex`, `atlantis_rt_set_pbr_decals`); extend C# `DecalTypes.cs` + `Native/*`; verify `spirv-val`, unit tests, new Fatal-VVL `tests/vulkan_backend/deferred_pbr_decals_gpu_tests.cpp`, C11 `v1.35`, `project_model` `1.35.`, C# `0 B` alloc tests, and `169/169` image regression goldens.
5. **Tidefront V0.10e Integration, Visual Calibration & PR:** Rebuild `v1.35` Windows SDK, bake procedural PBR decal texture sets (tank/tire mud tracks, glossy oil slicks, matte scorch craters, concrete grime) in `D:\Tidefront\tools\art\bind_estuary.py`, wire into `D:\Tidefront\EstuaryModule.cs` + self-test #31 (`0 B` alloc), run multi-angle Fatal-VVL screenshots (`0` errors) vs concept art, verify docs hygiene, and open a clean PR.

## Files Touched (expected)

- `src/rhi/include/atlantis/rhi/{types,command_list}.h`, `src/rhi/src/command_list.cpp`
- `src/vulkan_backend/src/{vulkan_device.cpp,vulkan_command_list.{h,cpp}}`
- `src/render_graph/src/execution.cpp`
- `shaders/{CMakeLists.txt,common/decal_shapes.slang,projected_decal/projected_decal.slang,deferred_opaque_probe/{pbr_decal_accum,pbr_decal_apply_surface,pbr_decal_apply_shading}.slang}`
- `src/renderer/{include/atlantis/renderer,src}/{projected_decals,deferred_frame,renderer,scene_render_pipeline}.*`
- `src/runtime/{include/atlantis/runtime/{decal_host,runtime_application}.h,src/{decal_host,runtime_application,frame_capture}.cpp}`
- `src/runtime/capi/{include/atlantis/runtime_capi/atlantis_runtime_capi.h,src/runtime_capi.cpp}`
- `src/csharp/Atlantis.Engine/{DecalTypes.cs,Native/{NativeMethods,NativeTypes,NativeRuntimeBridge}.cs}`
- `tests/{rhi,render_graph,shader_system,runtime,runtime/capi,tools/project_model,vulkan_backend,csharp}/`

## Sequencing & Dependencies

M1 → M2 → M3 → M4 → M5 (RHI/RenderGraph depthless ThreeHdr & RGB-only blend → Shaders & manifest → Renderer DBuffer & pool aliasing → Runtime/CAPI/C# host + Fatal-VVL GPU/golden verification → Tidefront V0.10e integration & PR).

## Verification Checklist

- [x] `spirv-val --target-env vulkan1.0` clean; `atlantis_shader_system_tests` pass (`<= 67` VS, `<= 277` total graphics, `<= 19` CS, Android `88/3` unchanged).
- [x] Unit tests pass: RenderGraph depthless `ThreeHdr`, `DecalHost` PBR validation/sorting/linear upload, C11 `v1.35`, `project_model` `1.35.`, C# `HeadlessDecalView` (`0 B` steady-state alloc).
- [x] Fatal-VVL GPU tests (`deferred_pbr_decals_gpu_tests.cpp`): lit albedo under direct/shadowed light, normal-map directional shading response, glossy vs matte roughness specular contrast, `Terrain`/`Geometry`/`Foliage` receiver-mask isolation, overlapping back-to-front compositing, baked AO preservation, and clean clear.
- [x] All `169/169` `atlantis_image_regression_gpu_tests` bit-identical; Linux CI docs-hygiene link check clean.
- [x] Live Tidefront V0.10e PBR decals (tracks, oil slicks, scorch craters, concrete grime) verified with Fatal VVL (`0` errors) and multi-angle screenshots vs concept art.

## Rollback & DoD

Revert cleanly (strictly additive; `0 B` VRAM / `0` passes when `pbrDecals == nullptr`; legacy `ProjectedDecal` `v1.13` and C ABI `v1.15`–`v1.33` untouched). Follows [definition-of-done.md](../process/definition-of-done.md).
