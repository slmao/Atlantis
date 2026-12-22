# Spec 0274 — Projected Ground Decals (RenderGraph Decal Pass, C ABI v1.13, and `IDecalView`)

- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2026-12-22
- **Related Plan(s):** [Plan 0274](../plans/0274-projected-ground-decals.md)
- **Approval:** slmao, 2026-12-22, joint Spec 0274 + Plan 0274 + ADR 0311 approval authorizing implementation through verification and PR (originally drafted as Spec 0271 / Plan 0271 / ADR 0308; renumbered to 0274 / 0274 / 0311 on merge with `main`)
- **Related ADR(s):** [ADR 0311](../adr/0311-projected-ground-decals-rendergraph-pass-and-capi-v1-13.md) (Accepted)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).
State each requirement once; link ADR rationale and map verification to the
requirements rather than adding duplicate acceptance or review-decision lists.
Keep implementation code, diffs, review transcripts, and execution logs in PRs.

## Summary

Add a first-class, hardware-instanced **Projected Ground Decal** system to Atlantis across RHI/Vulkan (`rhi::CullMode::Front`), Shader System (`projected_decal.slang`), `Atlantis Renderer` (a linear-HDR `projected_decals` RenderGraph pass running strictly after opaque lighting and strictly before transparent `Blend`/`Additive` passes on both Forward and Deferred paths), `Atlantis Runtime` (`DecalHost` with generational RGBA8 sRGB texture registry, frustum culling, deterministic batching, and live/capture parity), additive C ABI v1.13 (`atlantis_rt_decal_*` and `atlantis_rt_set_projected_decals`), and managed `Atlantis.Engine` (`IGameContext.Decals` / `IDecalView`, `LiveDecalView`, `HeadlessDecalView`).

## Motivation / Problem Statement

Today, Atlantis games that render tactical ground indicators, blast craters, scorch marks, road markings, capture zone perimeters, selection rings, or ford path indicators onto uneven 3D terrain (such as `Tidefront V0.4 Ebbtide Harbor`'s curved riverbanks, hills, bridge decks, and tidal South Ford) have no world-space depth-projected decal primitive. Games must either:

1. Place flat floating quads/boxes above the terrain — which visibly float over slopes, clip into curved hills/riverbeds, cause Z-fighting, and clutter entity transforms; or
2. Draw 2D screen-space HUD rings — which ignore terrain relief, camera perspective, and occluding structures/water.

Atlantis already has every underlying primitive needed for clean, zero-extension Vulkan 1.0 depth-projected OBB decals: sampleable `D32Sfloat` depth, exact world-position reconstruction (`inverseRelativeProjection`), hardware-instanced draws with vertex/fragment storage buffers (`binding 9` / `binding 10`), `AlphaBlend` and `Additive` HDR blending ([Spec 0261](0261-transparent-and-additive-fx-hardware-instancing.md)), and the generational RGBA8 texture host pattern ([Spec 0238](0238-ui-runtime-layout-cjk-input-and-batched-rendering.md)). Adding a single, bounded, zero-cost-when-empty projected decal pass solves terrain-conforming markings, craters, and tactical indicators for both Forward and Deferred scenes while letting transparent water (`Blend`) and combat FX (`Additive`) naturally composite *over* submerged ground decals.

## Goals

- Add `rhi::CullMode::Front` (`VK_CULL_MODE_FRONT_BIT`) so decal OBB volumes render back faces without near-plane clipping when the camera enters a large decal volume and without double-shading pixels.
- Provide one core Vulkan 1.0 Slang shader (`shaders/projected_decal/projected_decal.slang`, logical ID `"projected_decal"`) reconstructing world position and geometric surface normal (`ddx`/`ddy`) from the scene depth buffer, supporting both **analytical anti-aliased SDF shapes** (`Quad/Textured`, `Ring`, `DashedRing`, `SoftDisc`, `DashedStrip`) and optional **RGBA8 sRGB decal textures**, slope-angle fade, vertical box fade, and linear HDR / `Additive` glow.
- Insert an optional `projected_decals` RenderGraph pass in `Renderer::drawFrame()` strictly **after opaque lighting** (`DeferredResolve` or Forward opaque-only `draw`) and strictly **before transparent draws** (`DeferredBlend` / `decal_blended_composite` / `taa_blended_composite` / `dof_blended_composite`), TAA, DoF, Bloom, and `output_transform` — with **0 extra passes, 0 extra VRAM, and bit-identical output** whenever no decals are submitted.
- Add `atlantis::runtime::DecalHost` (bounded to `2,048` decals and `128` RGBA8 sRGB textures), integrated into both live `RuntimeApplication::runFrame()` and `frame_capture.cpp` (`CaptureFramePng`).
- Expose additive C ABI v1.13 exports and non-breaking managed `IGameContext.Decals` (`IDecalView` / `LiveDecalView` / `HeadlessDecalView`) with **`0 B` steady-state managed allocation** (`GC=(0,0,0)`).
- Validate on Windows (headless Vulkan GPU tests, Fatal-VVL clean, existing image regressions & Bistro Release gate clean) and downstream in `Tidefront V0.4 Ebbtide Harbor` (terrain-conforming zone rings, selection/order rings, submerged-at-high-tide South Ford strip, and blast scorch marks).

## Non-Goals

- G-buffer PBR normal/roughness/metallic modification (`DBuffer` decals writing into `opaque_surface`/`opaque_shading` before `DeferredResolve` — out of scope for v1; deferred to a future PBR-decal follow-up if surface-roughness decals are ever needed).
- Scene-asset `.ascene` grammar changes, authoring `Decal` ECS components, or Editor gizmos for static scene decals (this spec delivers the per-frame immediate-mode runtime/gameplay decal path mirroring `IHudView`/`IUiView`; static scene-authored decals can later feed the same `Renderer` `ProjectedDecalsInput`).
- Shadow casting by decals or decal projection onto transparent (`Blend`/`Additive`) surfaces (decals project exclusively onto opaque/alpha-masked scene depth so water, glass, and smoke naturally render on top of them).
- Stencil/per-entity decal receiver masks (deferred to a future depth-stencil or receiver-bitmask spec; slope-normal rejection already prevents decals from smearing across vertical walls).
- Linux build/CI support (excluded in Phase 1 per [AGENTS.md](../../AGENTS.md#phase-1-constraints-do-not-silently-expand-these)).

## Requirements

### Functional

- **R1 — RHI & Vulkan Backend `CullMode::Front` and Shader Pair Storage Forwarding:**
  - `atlantis::rhi::CullMode` adds enumerator `Front` after `Back` (`None`, `Back`, `Front`).
  - `VulkanDevice::createPipeline()` maps `CullMode::Front` to `VK_CULL_MODE_FRONT_BIT` (preserving CCW `frontFace`).
  - `atlantis_add_slang_shader_pair` (`src/shader_system/CMakeLists.txt`) and `atlantis_declare_base_shader` (`shaders/CMakeLists.txt`) forward optional `VERTEX_STORAGE_BUFFER` and `FRAGMENT_STORAGE_BUFFER_COUNT` flags to `atlantis_shader_compiler` (which already implements both flags).

- **R2 — Projected Decal Shader, Unit Cube Geometry & GPU Record Contract:**
  - `shaders/projected_decal/projected_decal.slang` is declared in `shaders/CMakeLists.txt` with logical ID `"projected_decal"`, group `runtime`, `UNIFORM_STAGES vertex+fragment`, `SAMPLER_COUNT 2`, `VERTEX_PUSH_BYTES 80`, `FRAGMENT_PUSH_BYTES 80`, `VERTEX_STORAGE_BUFFER`, and `FRAGMENT_STORAGE_BUFFER_COUNT 1`.
  - Descriptor bindings on set 0 reuse existing RHI slots verbatim:
    - `binding 0` (`Vertex | Fragment`): `CameraUniform` (`hasCameraUniformBinding = true`)
    - `binding 1` (`Fragment`): scene `depthImage` (`bindDepthTexture(1, depthTarget, nearestSampler)`)
    - `binding 2` (`Fragment`): `decalTexture` (`bindTexture(2, texture, sampler)`, built-in 1×1 white `Rgba8Srgb` when `textureHandle == 0`)
    - `binding 9` (`Vertex`): `StructuredBuffer<DecalGpuRecord> decalRecordsVert`
    - `binding 10` (`Fragment`): `StructuredBuffer<DecalGpuRecord> decalRecordsFrag`
  - Normative GPU layouts (verified by `static_assert`):
    - `ProjectedDecalPushConstants` (`80 B`): `float4x4 inverseRelativeProjection` (`64 B`), `float2 inverseExtent` (`8 B`), `uint32_t firstInstance` (`4 B`), `uint32_t flags` (`4 B`).
    - `DecalGpuRecord` (`176 B`, std430 16-byte aligned): `float4x4 decalToWorld` (`64 B`), `float4x4 worldToDecal` (`64 B`), `float4 color` (`16 B`, linear HDR RGB + straight alpha), `float4 shapeParams` (`16 B`: `shapeKind`, `param0`, `param1`, `param2`), `float4 fadeAndUv` (`16 B`: `normalFadeMin`, `verticalFade`, `uvScaleX`, `uvScaleY`).
  - Geometry: static unit cube `[-0.5, +0.5]^3` (`8` `Float3` vertices, `36` `uint16` CCW outward-facing indices), rasterized with `CullMode::Front`, `hasDepthAttachment = false`, `depthTestEnabled = false`, `depthWriteEnabled = false`, `HdrFormat::Rgba16Float`, and two cached pipelines: `ColorBlendMode::AlphaBlend` and `ColorBlendMode::Additive`.
  - Fragment projection behavior:
    - Samples opaque depth at `int3(int2(position.xy), 0)`; discards if `depth >= 1.0`.
    - Reconstructs `worldPosition` from `depth`, `ndc`, `camera.projection`, `camera.cameraWorldPosition`, and `inverseRelativeProjection` (identical math to `shaders/deferred_opaque_probe/resolve.slang`).
    - Transforms `worldPosition` into OBB local space via `worldToDecal`; discards if `any(abs(localPos) > 0.5)`.
    - Evaluates camera-oriented geometric normal via `ddx(worldPosition)` / `ddy(worldPosition)` (oriented toward `-relativePosition` to eliminate handedness dependence); smooth-fades coverage against `abs(dot(geoNormal, decalUpWorld))` over `[normalFadeMin, normalFadeMin + 0.15]` when `normalFadeMin > -0.5` (rejecting steep walls/cliffs cleanly without vertical texture stretching), and smooth-fades vertically near `|localPos.y| -> 0.5` over `verticalFade`.
    - Evaluates UV `(localPos.x + 0.5, localPos.z + 0.5) * fadeAndUv.zw`, computes analytical anti-aliased (`fwidth`) coverage for the 5 closed `DecalShape` modes (`0 = Quad/Textured`, `1 = Ring`, `2 = DashedRing`, `3 = SoftDisc`, `4 = DashedStrip`), modulates by `decalTexture.SampleLevel(uv, 0.0)` and `rec.color`, and discards pixels with effective alpha `<= 1e-4`.

- **R3 — RenderGraph `projected_decals` Pass (`Atlantis Renderer` — Forward & Deferred):**
  - New header `src/renderer/include/atlantis/renderer/projected_decals.h` defines `DecalBlendMode` (`AlphaBlend`, `Additive`), `DecalShape` (`Quad`, `Ring`, `DashedRing`, `SoftDisc`, `DashedStrip`), `DecalGpuRecord`, `ProjectedDecalPushConstants`, `ProjectedDecalBatch`, and borrowed `ProjectedDecalsInput` (`hdrTarget`, `blendContinuation`, `copyPipeline`, `alphaPipeline`, `additivePipeline`, `depthSampler`, `defaultWhiteTexture`, `defaultSampler`, `cubeVertexBuffer`, `cubeIndexBuffer`, `instanceStorageBuffer`, `pushConstants`, `batches`).
  - `FrameRenderParams` gains trailing default `const ProjectedDecalsInput* projectedDecals = nullptr;`.
  - When `projectedDecals == nullptr || projectedDecals->batches.empty()`, `Renderer::drawFrame()` declares **zero** decal passes/resources and executes the exact existing Forward/Deferred RenderGraph unchanged.
  - When active (`!projectedDecals->batches.empty()`):
    - **Deferred path:** Runs immediately after `DeferredResolve` (and before `TAA`, `DoF`, `DeferredBlend`, `Bloom`, `output_transform`). Reads `postResource` (`ShaderRead`) and `depthResource` (`ShaderRead`), writes `decal_hdr` (`ColorAttachmentOutput`): copies `*postColor` via `copyPipeline` (reusing `temporal_antialiasing/composite` exact texel load), then issues one `drawIndexedInstanced(36, batch.instanceCount, 0, 0, 0)` per batch with `pushConstants.firstInstance = batch.firstInstance`. Updates `postResource`/`postColor` so `TAA`/`DoF`/`DeferredBlend`/`Bloom`/`output_transform` seamlessly consume it; transparent `Blend`/`Additive` draws in `DeferredBlend` automatically composite over decals.
    - **Forward path:** `drawPass` executes `recordScene<true>` (opaque-only, mirroring `temporal`/`depthOfField`), requiring a sampleable main `depthTarget`. `projected_decals` reads `postResource` + `depthResource` (`ShaderRead`) and writes `decal_hdr`, updating `postResource`/`postColor`. If the scene contains any transparent (`Blend`/`Additive`) draw items and neither `temporal->composition` nor `depthOfField->continuation` already provides a late transparent pass, `Renderer::drawFrame()` declares `decal_blended_composite` using `projectedDecals->blendContinuation` (`ColorAttachmentOutput` + `DepthAttachmentReadOnly`) to copy `postColor` and run `drawBlends(cmd)` cleanly on top of decals.
    - `FrameDrawStats::mainPassDrawCalls` increments by the number of submitted decal instanced draw calls.

- **R4 — Runtime `DecalHost`, Lazy GPU Resources, Frustum Culling & Capture Parity:**
  - `atlantis::runtime::DecalHost` (`src/runtime/include/atlantis/runtime/decal_host.h`, `src/runtime/src/decal_host.cpp`) manages:
    - Generational RGBA8 sRGB texture registry (`kMaxTextures = 128`, `kMaxTextureDim = 2048`, linear/nearest samplers, handle `0` = built-in 1×1 white `Rgba8Srgb`).
    - Atomic per-frame decal submission (`kMaxDecals = 2048`): validates finite `position[3]`, finite `eulerRadians[3]` (matching `AtlantisTransform` / `world::Transform` XYZ Euler convention so `(0, yaw, 0)` projects vertically along local `-Y` onto the XZ ground plane), strictly positive finite `halfExtents[3]`, finite `color[4]` with alpha in `[0, 1]`, finite `shapeParams[3]` / `normalFadeMin` / `verticalFade` / `uvScale[2]`, valid `shape` (`0..4`), valid `blendMode` (`0..1`), and valid `textureHandle` (`0` or live handle). Invalid submission fails atomically without modifying the currently stored decal list.
    - Pure-CPU `buildPreparedBatches(primaryFrustumClip)` (unit-testable without GPU): computes `decalToWorld` and exact analytical inverse `worldToDecal`, frustum-culls decal OBB corners against `primaryFrustumClip` (when provided), stably sorts surviving decals by `(sortOrder, blendMode, textureHandle)`, packs `DecalGpuRecord`s, and emits contiguous `ProjectedDecalBatch` runs.
    - Lazy GPU initialization: allocates cube VB/IB, `AlphaBlend`/`Additive` pipelines, growable host-visible `BufferPurpose::Storage` SSBO, `decalHdrTarget`, optional Forward `blendContinuation` HDR target, and (on Forward-only views when `depthTexture` is not yet sampleable) upgrades `depthTexture` to `.sampled = true` **only** when `>= 1` decal is submitted. When `clearDecals()` is called or no decals exist, **0 B** of decal targets/SSBOs are allocated.
  - Both `RuntimeApplication::runFrame()` and `frame_capture.cpp` pass `DecalHost`'s prepared `ProjectedDecalsInput` into `SceneRenderPipeline` / `Renderer::drawFrame()` so `CaptureFramePng` and remote captures match live swapchain pixels identically.

- **R5 — Additive C ABI v1.13 (`atlantis_runtime_capi`):**
  - Bump `ATLANTIS_CAPI_VERSION_MINOR` from `12u` to `13u` (`1.13.0`), leaving all v1.0–v1.12 symbols ABI-frozen.
  - Add C11-compatible enums/structs (`AtlantisDecalShape`, `AtlantisDecalBlendMode`, and `AtlantisProjectedDecal` with leading `uint32_t struct_size`, `float position[3]`, `float euler_radians[3]`, `float half_extents[3]`, `float color[4]`, `float shape_params[3]`, `float normal_fade_min`, `float vertical_fade`, `float uv_scale[2]`, `uint32_t shape`, `uint32_t blend_mode`, `uint32_t texture_handle`, `int32_t sort_order`) and 3 exports in `atlantis_runtime_capi.h` / `runtime_capi.cpp`:
    - `atlantis_rt_decal_upload_texture_rgba8(rt, width, height, rgba_pixels, byte_count, filter, out_handle)`
    - `atlantis_rt_decal_release_texture(rt, handle)`
    - `atlantis_rt_set_projected_decals(rt, decals, count)` (`count == 0` clears; validates `struct_size`, bounds, finite values, and handle validity before atomic commit).

- **R6 — Managed C# `Atlantis.Engine` `IDecalView` Surface:**
  - Add `src/csharp/Atlantis.Engine/DecalTypes.cs` defining `DecalShape`, `DecalBlendMode`, `DecalColor` (with `FromSrgb` helper for clean linear HDR conversion), `DecalTextureHandle`, `ProjectedDecal`, `IDecalView`, `EmptyDecalView`, and `HeadlessDecalView` (pure-managed deterministic recorder for `ReplayRunner` and unit tests).
  - Extend `IGameContext` (`Interfaces.cs`) with non-breaking default property: `IDecalView Decals => EmptyDecalView.Instance;`.
  - Add P/Invoke bindings in `Native/NativeMethods.cs` + `Native/NativeTypes.cs` + `Native/NativeRuntimeBridge.cs`, and implement `LiveDecalView` in `GameHost.cs` using a pre-allocated scratch array flushed once per frame via a single `atlantis_rt_set_projected_decals` call (`0 B` steady-state managed allocation).

### Non-functional

- **Performance:** Zero extra passes/draws/VRAM when no decals are active (Bistro Release `--gate --json` unaffected). With `64–256` active tactical decals sharing `2` blend modes and `0–2` textures, GPU submission collapses to **`2–4` instanced draw calls** (`< 0.35 ms` GPU on RX 7900 XT at 1080p) and `1` C#→C++ P/Invoke crossing per frame with **`GC = (0, 0, 0)`**.
- **Memory:** `0 B` lazily when unused; when active, `1` RGBA16F HDR target (`~16 MiB` at 1080p, plus `1` optional Forward blend continuation target only if Forward + transparents + no TAA/DoF), `176 B × N` host-visible SSBO (`~360 KiB` at max `2,048` decals), and `168 B` static unit cube VB/IB.
- **Portability (within the Vulkan-only Phase 1 constraint):** Uses core Vulkan 1.0 features only (`VK_CULL_MODE_FRONT_BIT`, `VK_FORMAT_D32_SFLOAT` sampled depth, `VK_DESCRIPTOR_TYPE_STORAGE_BUFFER`, `80 B` push constants); identical across Windows and Android; zero Vulkan extensions; zero Linux additions.
- **Module Boundaries:** `Atlantis RHI` exposes zero Vulkan types; `Atlantis Renderer` remains strictly `Core + RHI + RenderGraph` (`tests/renderer/module_boundary_tests.cpp`); `Atlantis Runtime` owns `DecalHost` and texture upload; P/Invokes stay strictly under `src/csharp/Atlantis.Engine/Native/`.

## Proposed Design

1. **RHI + Vulkan (`CullMode::Front`):** Add `Front` to `rhi::CullMode` (`types.h`) and `case CullMode::Front: VK_CULL_MODE_FRONT_BIT;` (`vulkan_device.cpp`).
2. **Shader System (`projected_decal.slang`):** Forward `VERTEX_STORAGE_BUFFER` and `FRAGMENT_STORAGE_BUFFER_COUNT` in `atlantis_add_slang_shader_pair` / `atlantis_declare_base_shader`; author `shaders/projected_decal/projected_decal.slang` with exact `resolve.slang` depth→world reconstruction, `ddx`/`ddy` slope rejection, vertical fade, 5 analytical anti-aliased SDF shapes, and optional sRGB texture sampling.
3. **Renderer (`projected_decals.h` + `renderer.cpp` + `scene_render_pipeline.*`):** Add `ProjectedDecalsInput` to `FrameRenderParams`; insert the `projected_decals` pass after `DeferredResolve` (Deferred) or opaque-only `draw` (Forward) and before `TAA`/`DoF`/`DeferredBlend`/`decal_blended_composite`/`Bloom`/`output_transform`.
4. **Runtime (`DecalHost` + `RuntimeApplication` + `frame_capture.cpp`):** Implement `DecalHost` mirroring `UiRenderHost`'s generational RGBA8 texture registry + pure-CPU OBB matrix/frustum/batch builder + lazy GPU allocation; wire into live view and capture path.
5. **C ABI v1.13 + C# `Atlantis.Engine` (`IDecalView`):** Add C11 structs and 3 exports in `atlantis_runtime_capi.h`/`runtime_capi.cpp`, and `DecalTypes.cs` + `LiveDecalView` + `HeadlessDecalView` + `IGameContext.Decals` with `0 B` steady-state managed allocation.

## Architectural Impact

Yes — this spec extends the backend-agnostic RHI rasterizer enum (`rhi::CullMode::Front`), adds a new linear-HDR RenderGraph pass inside `Renderer::drawFrame()` across both Forward and Deferred paths, adds a Runtime-owned immediate-mode decal host (`DecalHost`) with a generational RGBA8 texture registry, bumps the public C ABI minor version (`1.12.0 → 1.13.0`), and adds a non-breaking default property (`IGameContext.Decals`) in `Atlantis.Engine`.

- **ADR:** [ADR 0311 — Projected Ground Decals RenderGraph Pass and Additive C ABI v1.13](../adr/0311-projected-ground-decals-rendergraph-pass-and-capi-v1-13.md) (`Accepted`; extends [ADR-0022](../adr/0022-minimal-renderer-public-api-and-resource-ownership.md), [ADR 0237](../adr/0237-renderer-scene-pipeline-and-view-orchestration-boundary.md), [ADR 0246](../adr/0246-runtime-capi-and-managed-engine-host-boundary.md), [ADR 0279](../adr/0279-ui-afont-baking-rendergraph-batching-and-capi-v1-9.md), and [ADR 0298](../adr/0298-additive-alpha-mode-and-transparent-hardware-instancing.md)).

## Alternatives Considered

1. **Deferred-only G-buffer (`DBuffer`) decals modifying `opaque_surface`/`opaque_shading` before `DeferredResolve`:** Rejected for v1 because it fails on the Forward render path (which remains Atlantis's default when Deferred is not requested), requires splitting `OpaqueRecords` or adding multi-attachment `AttachmentLoad::Load` blending across 3 MRTs (which is explicitly prohibited by existing MRT blend invariants), and cannot express linear HDR emissive/additive tactical rings cleanly.
2. **Post-`output_transform` LDR depth-projected overlay (next to `ViewportOverlay`):** Rejected because transparent surfaces such as water (`Blend`, `depthWriteEnabled = false`) and smoke would be painted *underneath* ground decals instead of submerging/occluding them, and emissive decals could not participate in HDR Bloom or tone mapping.
3. **CPU terrain-mesh triangle clipping / skirt generation per decal:** Rejected because it requires CPU copies of arbitrary scene meshes, breaks on animated/imported assets, scales poorly with dynamic moving order pings/rings, and causes Z-fighting bias hacks across varying camera near/far planes.
4. **Adding a `.ascene` `Decal` ECS component in v1 instead of an immediate-mode `IDecalView`:** Rejected for this slice to avoid coupling a rendering primitive to scene-schema fingerprinting ([Spec 0049](0049-schema-driven-authoring-scene.md)), Editor gizmos, and serializer round-tripping before dynamic gameplay decals are proven; a future `Decal` component spec can directly emit into the same `ProjectedDecalsInput`.

## Testing & Verification Plan

- **CPU Unit Tests (`R1, R2, R4, R5, R6`):**
  - `tests/runtime/decal_host_tests.cpp`: `DecalHost` generational texture handles, stale/invalid handle rejection, atomic invalid-batch rejection, `kMaxDecals` boundary, OBB `decalToWorld * worldToDecal == I` accuracy across arbitrary yaw/pitch/roll/non-uniform scale, frustum culling inclusion/exclusion, and deterministic `(sortOrder, blendMode, textureHandle)` batch coalescing.
  - `tests/renderer/module_boundary_tests.cpp` & `tests/renderer/scene_render_pipeline_tests.cpp`: verify `Atlantis Renderer` stays strictly `Core + RHI + RenderGraph` and `FrameRenderParams` defaults remain zero-cost.
  - `tests/runtime/capi/capi_header_c11_test.c` & `tests/runtime/capi/runtime_capi_tests.cpp`: verify C11 header cleanliness, `ATLANTIS_CAPI_VERSION_MINOR == 13`, null/bad-size/non-finite/unknown-handle rejection, texture upload/release, and valid decal submission/clear.
  - `tests/csharp/Atlantis.Engine.Tests/Program.cs`: verify `HeadlessDecalView` recording, `DecalColor.FromSrgb`, `IGameContext.Decals` default compatibility, and `EmptyDecalView` no-op safety.
- **Headless Vulkan GPU Integration Tests (`R1, R2, R3, R4`):**
  - New `tests/vulkan_backend/projected_decal_gpu_tests.cpp` running under Fatal Vulkan Validation Layers (`VVL_HITS=0`):
    - **Sloped/curved ground projection (Forward & Deferred parity):** Project `Ring`, `DashedRing`, `SoftDisc`, `DashedStrip`, and RGBA8 textured `Quad` onto a sloped/stepped opaque floor; assert pixels inside the projected shape match expected color while sky pixels (`depth == 1.0`) and pixels outside the OBB remain untouched.
    - **Slope-normal wall rejection:** Project a ground decal straddling a floor + adjacent vertical `90°` wall; assert floor pixels receive the decal while vertical wall pixels are rejected cleanly (`normalFadeMin`).
    - **Camera-inside-OBB test (`CullMode::Front`):** Place camera inside a large decal OBB looking down at the floor; assert the decal still renders completely with zero near-plane clipping.
    - **Transparent water over decal:** Place a semi-transparent `Blend` water plane above a ground decal; assert water composites *over* the decal on both Forward (`decal_blended_composite`) and Deferred (`DeferredBlend`).
    - **`Additive` glow & multi-decal instanced batching:** Submit multiple overlapping `Additive` decals in one batch and verify single-draw instancing + additive radiance sum.
    - **Zero-decal identity:** Verify empty decal submission produces bit-identical output and zero extra draws.
- **Image Regression & Performance Gate (`R3`):**
  - Run existing `tests/image_regression/` goldens (zero golden re-captures permitted).
  - Run Release Bistro performance gate (`--gate --applies` and `--gate --json`) confirming zero regression when decals are inactive.
- **Downstream Real-World Validation (`Tidefront V0.4 Ebbtide Harbor`):**
  - Restage `atlantis-sdk-win-x64`, adopt `context.Decals` in `D:\Tidefront\EstuaryModule.cs` for 5 Control Zone dashed rings, squad selection/order rings, curved riverbed South Ford strip (verified submerged under high tide!), and blast scorch marks; verify `VVL_HITS=0`, `GC=(0,0,0)`, and Release frame time within budget.

## Risks & Open Questions

- **Forward-path depth-target upgrade on first decal submission:** On Forward scenes without TAA/DoF/SSGI, `SceneRenderView::depthTexture` is initially created with `.sampled = false` (`scene_render_pipeline.cpp:611`). Upgrading `depthTexture` to `.sampled = true` lazily on the first non-empty decal frame matches `prepareTemporalResources()` / `prepareDepthOfField()`'s proven pattern (`view_effects.cpp:537`). Since `ensureLiveAttachments()` runs before command-list recording (and `acquireNextImage` drains the previous frame), swapping `view.depthTexture` to a sampleable texture before `drawFrame()` is safe and incurs zero overhead on scenes that never submit decals.
- **Screen-space derivative (`ddx`/`ddy`) seam at depth discontinuities:** At sharp silhouette edges (e.g., a soldier's boot standing on terrain inside a capture ring), `ddx(worldPosition)` across a 2×2 quad spans the depth jump, which can briefly flatten `geoNormal` along the 1-pixel silhouette edge. This is standard in depth-only screen-space decals and naturally fades out the 1-pixel silhouette seam rather than bleeding onto the character; if sub-pixel silhouette precision is ever required on Deferred, a future follow-up can optionally read `opaque_shading` G-buffer normals when `deferredActive == true`.
- **Single-frame `DecalHost` VRAM budget on Deferred:** Reusing `kDeferredExtendedPeakBudget` (`168 MiB`) or keeping `decalHdrTarget` lazily allocated (`~16 MiB` at 1080p) only when `hasDecals()` keeps decal-free Deferred scenes strictly within existing `kDeferredSettledBudget` (`72 MiB`).

## Out of Scope / Future Work

- G-buffer PBR normal/roughness/metallic modification (`DBuffer` decals).
- Scene-authored persistent `Decal` ECS component in `.ascene` / `Atlantis Authoring` / `Atlantis Editor`.
- Per-entity decal receiver bitmask / stencil exclusion (e.g., excluding dynamic skinned characters from ground scorch decals).
- Animated tidal water surface shader (`E3` in roadmap — separate future Spec).
