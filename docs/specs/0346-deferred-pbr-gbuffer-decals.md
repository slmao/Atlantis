# Spec 0346: Deferred PBR G-Buffer Decals (DBuffer MRT, Receiver Masks & C ABI v1.35)

- **Status:** Approved (slmao, 2026-12-28) | **Author:** slmao | **Created:** 2026-12-28
- **Plan:** [Plan 0346](../plans/0346-deferred-pbr-gbuffer-decals.md) | **ADR:** [ADR 0380](../adr/0380-deferred-pbr-gbuffer-decals-mrt-blend-and-capi-v1-35.md) (`Accepted`)

## Summary

Adds hardware-instanced **Deferred PBR G-Buffer Decals** that project **Albedo, Tangent-Space Normal, Roughness, Metallic, and AO** into a pre-resolve 3-MRT DBuffer (`DeferredDecalsAccum -> DeferredDecalsApplySurface -> DeferredDecalsApplyShading`) strictly after `TerrainBaseBlend` and strictly before `DeferredResolve`, `AmbientOcclusion`, and `GI`. Decals receive Atlantis's full PBR lighting stack (cascaded + contact shadows, point/spot/area lights, ProbeHybrid/Surfel GI, specular IBL, shoreline wetness, aerial sun-scattering fog, and filmic tone mapping), support per-decal surface receiver masks (`Terrain`, `Geometry`, `Foliage`), and expose an additive **C ABI `v1.35`** and `Atlantis.Engine.IDecalView` surface alongside untouched legacy unlit `ProjectedDecal` (`v1.13`). Delivers zero passes, zero draws, and `0 B` VRAM when unused (`169/169` goldens bit-identical).

## Goals / Non-Goals

- **Goals:** Smoothly alpha-blended overlapping PBR decals (tire/tank tracks, mud, glossy oil slicks, matte scorch craters, concrete grime) with independent Albedo/Normal/PBR channel weights; core Vulkan 1.0 only (no `independentBlend` or `dualSrcBlend`); linear `Rgba8Unorm` texture upload support for Normal/ARM maps; receiver-mask filtering reusing `payload.a` (`records[2].a`) so ground decals never smear across vehicles or foliage; `0 B` steady-state CPU/managed allocation; `<= +2` lazy transient `RGBA16F` targets via `HdrTransientPool` aliasing (and `0 B` when inactive).
- **Non-Goals:** Replacing legacy unlit `ProjectedDecal` (Spec 0274 — remains the right path for glowing tactical/UI ground rings on both Forward & Deferred); Forward-path PBR decal lighting (Forward accepts `PbrDecal` commands cleanly with zero passes/errors, matching `TerrainBaseBlend` precedent); decals writing emissive `records[2].rgb` or modifying `CameraUniform`; scene-file schema or Editor Inspector panels (deferred to a follow-up Studio spec).

## Requirements

- **R1 — Minimal RHI / Vulkan / RenderGraph Widening (Core Vulkan 1.0):**
  - Add `rhi::ColorBlendMode::PremultipliedAlphaRgbOnly` (`srcColor=ONE, dstColor=ONE_MINUS_SRC_ALPHA, srcAlpha=ZERO, dstAlpha=ONE`) so in-place compositing onto `records[0]` preserves baked mesh cavity AO in `.a`.
  - Allow `ColorAttachmentLayout::ThreeHdr` in `vulkan_device.cpp` with `hasDepthAttachment == false` and `colorBlendMode == PremultipliedAlpha` (all 3 MRTs share identical blend state — zero `independentBlend` feature required).
  - Add depthless overload `CommandList::beginThreeColorRendering(c0, c1, c2, Texture* depth, colorClear, depthClear)` (preserving existing `Texture&` signature) and permit `depth == nullptr` in `render_graph::validateThreeColorPass()` when no `DepthAttachmentReadWrite` usage is declared.
- **R2 — Shaders & Manifest (`+1` VS, `+3` FS, `+0` CS, `+0` Android):**
  - Extract shared SDF shape evaluator into `shaders/common/decal_shapes.slang` (included by both `projected_decal.slang` and `pbr_decal_accum.slang`, preserving `projected_decal` byte-for-byte behavior).
  - Add `shaders/deferred_opaque_probe/pbr_decal_accum.slang` (`ID "deferred/pbr_decal_accum"`, `GROUPS windows_deferred runtime`, `SAMPLER_COUNT 6`, `80 B` push constants, `binding 9` VS + `binding 10` FS `StructuredBuffer<PbrDecalGpuRecord>` `208 B` std430):
    - Samples `depth` (`1`), `shading` (`2`), `payload` (`3`), `albedoMap` (`4`), `normalMap` (`5`), `armMap` (`6`).
    - Rejects sky (`payload.a == 0`), unlit (`baseClass == 3`), and pixels failing `receiverMask` (`bit 0 = Terrain`, `bit 1 = Geometry`, `bit 2 = Foliage`, using `records.slang` helpers).
    - Reconstructs world position & OBB local coords `[-0.5, 0.5]^3`; applies vertical fade and smooth G-Buffer normal slope fade (`dot(baseNormal, decalUp)`).
    - Perturbs `baseNormal` in the Gram-Schmidt OBB tangent frame aligned with `+X`/`+Z` UVs using tangent-space OpenGL `normalMap` (`xy *= normalStrength`); modulates `albedo` by `lerp(1.0, arm.r, aoStrength)`, `roughness = clamp(roughFactor * arm.g, 0.04, 1.0)`, `metallic = saturate(metalFactor * arm.b)`.
    - Outputs 3 premultiplied DBuffer targets: `SV_Target0 = (albedo * aC, aC)`, `SV_Target1 = (perturbedN * aN, aN)`, `SV_Target2 = (rough * aP, metal * aP, ao * aP, aP)`.
  - Add `shaders/deferred_opaque_probe/pbr_decal_apply_surface.slang` (`ID "deferred/pbr_decal_apply_surface"`, shares `ambient_occlusion/ao` VS, `SAMPLER_COUNT 1`, `PremultipliedAlphaRgbOnly`) writing in-place onto `records[0]` (`AttachmentLoad::Load`).
  - Add `shaders/deferred_opaque_probe/pbr_decal_apply_shading.slang` (`ID "deferred/pbr_decal_apply_shading"`, shares `ambient_occlusion/ao` VS, `SAMPLER_COUNT 3`, `Disabled`) merging `oldShading` + `dbufNormal` + `dbufRma` -> `float4(encodeOctahedralNormal(normalize(baseN * (1 - dbufN.a) + dbufN.rgb)), rough, metal)` into `shading_decaled`.
- **R3 — Renderer & Transient Pool Aliasing (`src/renderer/`):**
  - Add `PbrDecalGpuRecord` (`208 B`), `DeferredPbrDecalBatch`, `DeferredPbrDecalsInput`, and `recordDeferredPbrDecals(...)` in `projected_decals.{h,cpp}`; attach `const DeferredPbrDecalsInput* pbrDecals = nullptr` to `DeferredFrameInput` and `SceneRenderBindings`.
  - In `Renderer::drawFrame()`: schedule `DeferredDecalsAccum -> DeferredDecalsApplySurface -> DeferredDecalsApplyShading` strictly after `TerrainBaseBlend` and strictly before `DeferredResolve`, `AmbientOcclusion`, and `GI`. Alias `shading_decaled` onto `dbufAlbedo`'s freed physical slot via `HdrTransientPool` (peak `6` `RGBA16F` targets total; `<= +2` lazy targets on ProbeHybrid GI, `0` extra targets on SSGI+SpecularGI; `0 B` when `pbrDecals == nullptr`). Update all downstream `records[0]`/`records[1]` consumers (`DeferredResolve`, `AO`, `ProbeGI`, `Surfel`, `SSGI`, `SpecularGI`) to bind `resolvedSurfaceRecordIdx` and `resolvedShadingRecordIdx`.
- **R4 — Runtime `DecalHost`, C ABI `v1.35` & C# `Atlantis.Engine`:**
  - Extend `DecalHost` (`kMaxTextures = 256`, optional `linearColorSpace` upload via `Rgba8Unorm`, built-in 1×1 linear flat normal `(128,128,255,255)` and linear white `(255,255,255,255)`). Add `DeferredPbrDecalCommand`, atomic `setPbrDecals`/`clearPbrDecals`, frustum culling & deterministic `(sortOrder, albedoHandle, normalHandle, armHandle)` batching, and lazy `prepareDeferredPbrForFrame(...)` forwarded in `RuntimeApplication` and `frame_capture.cpp` (live + capture parity).
  - Bump `ATLANTIS_CAPI_VERSION_MINOR = 35u`; add `AtlantisDecalColorSpace`, `ATLANTIS_DECAL_RECEIVER_*`, `AtlantisPbrDecalV1` (`struct_size`-validated), `atlantis_rt_decal_upload_texture_rgba8_ex`, and `atlantis_rt_set_pbr_decals` (`v1.13`–`v1.33` untouched).
  - Add C# `DecalColorSpace`, `[Flags] DecalReceiverMask`, `PbrDecal`, ergonomic `DecalViewExtensions.DrawPbr*` helpers, and additive `IDecalView` methods (`PbrCount`, `UploadTextureRgba8(..., DecalColorSpace)`, `DrawPbr`, `ClearPbr`) on `EmptyDecalView`, `HeadlessDecalView`, and `NativeRuntimeBridge` (`SupportsPbrDecals => _abiMinor >= 35u`, `0 B` steady-state alloc).

## Architectural Impact

Small, strictly additive widening in RHI (`ColorBlendMode::PremultipliedAlphaRgbOnly`, depthless `beginThreeColorRendering`), Vulkan Backend (`ThreeHdr` depthless + `PremultipliedAlpha`), and RenderGraph (`validateThreeColorPass` depthless). Adds `1` VS + `3` FS desktop deferred SPIR-Vs (`<= 67` VS, `<= 277` total graphics, `<= 19` CS, Android `88/3` unchanged), zero `CameraUniform` growth, and additive C ABI `v1.35`. Rationale in [ADR 0380](../adr/0380-deferred-pbr-gbuffer-decals-mrt-blend-and-capi-v1-35.md).

## Verification & Risks

- **Tests:** `spirv-val --target-env vulkan1.0` + `shader_manifest_tests`; RHI/RenderGraph depthless `ThreeHdr` + `PremultipliedAlphaRgbOnly` unit tests; `DecalHost` PBR validation/sorting/batching & linear texture upload tests; Fatal-VVL GPU test (`deferred_pbr_decals_gpu_tests.cpp`) verifying lit albedo under shadow/direct light, normal-map directional shading shift, glossy vs matte specular contrast, receiver-mask isolation (terrain vs geometry vs foliage), overlapping back-to-front compositing, AO preservation, and clean clear; C11 `v1.35` + `project_model` `1.35.` + C# `HeadlessDecalView` (`0 B` alloc); all `169/169` goldens bit-identical; live Tidefront V0.10e multi-angle screenshots & Fatal VVL (`0` errors).
- **Risks:** Overlapping high-count large decals increase fragment overdraw during `DeferredDecalsAccum` (mitigated: hardware instancing, tight OBB Y extents, frustum culling, and receiver-mask early discard before texture fetches).
