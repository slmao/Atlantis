# Spec 0281 — Water Surface Pass (Depth Absorption, Shoreline Foam, Animated Ripples, C ABI v1.15, and `IWaterView`)

- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2026-12-22
- **Related Plan(s):** [Plan 0281](../plans/0281-water-surface-shoreline-foam-and-animated-ripples.md)
- **Approval:** slmao, 2026-12-22, joint Spec 0281 + Plan 0281 + ADR 0318 approval authorizing implementation through verification and PR
- **Related ADR(s):** [ADR 0318](../adr/0318-water-surface-rendergraph-pass-and-capi-v1-15.md) (Accepted)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).
State each requirement once; link ADR rationale and map verification to the
requirements rather than adding duplicate acceptance or review-decision lists.
Keep implementation code, diffs, review transcripts, and execution logs in PRs.

## Summary

Add a first-class, core Vulkan 1.0 **Water Surface** rendering pass (`water_surfaces`) to Atlantis across Shader System (`shaders/water_surface/water_surface.slang`), `Atlantis Renderer` (a linear-HDR RenderGraph pass running strictly after opaque lighting and `projected_decals` and strictly before transparent `Blend`/`Additive` draws on both Forward and Deferred paths), `Atlantis Runtime` (`WaterHost` with atomic per-frame water surface submission, frustum culling, lazy GPU resource allocation, and live/capture parity), additive C ABI v1.15 (`atlantis_rt_set_water_surfaces`), and managed `Atlantis.Engine` (`IGameContext.Water` / `IWaterView`, `LiveWaterView`, `HeadlessWaterView`). The pass reads scene opaque depth and pre-water HDR color to deliver Beer-Lambert depth absorption, depth-clamped underwater refraction, automatic depth-difference shoreline and obstacle foam, animated analytical multi-octave normal ripples with current flow, Schlick Fresnel sky IBL reflections, GGX sun specular glints, and scene height/exponential fog — with **0 extra passes, 0 extra VRAM, and bit-identical output** when no water surfaces are submitted.

## Motivation / Problem Statement

Today, Atlantis games that feature rivers, harbors, or dynamic tides (such as `Tidefront V0.4 Ebbtide Harbor`'s 240-second rising/falling estuary channel and submerged South Ford sandbar) must represent water as a static opaque or flat-alpha PBR quad. That approach suffers from four visual and gameplay readability limitations:

1. **No depth perception:** Flat water looks identically opaque over a `0.15 m` shallow ford sandbar and a `4.5 m` deep river channel, hiding tidal water depth and submerged terrain/decals.
2. **No shoreline or obstacle contact:** Water clips rigidly into riverbanks, concrete bridge piers, rocks, and wading soldiers without foam or edge feathering.
3. **Static surface:** Without time-animated normal ripples, current flow, and sun specular sparkle, large water planes read as flat painted concrete at RTS distances.
4. **Refraction/compositing ordering:** Standard transparent `Blend` meshes cannot sample the lit underwater HDR color buffer or scene opaque depth buffer to distort and attenuate submerged riverbed features (including [Spec 0274](../specs/0274-projected-ground-decals.md) projected ground decals).

Atlantis already has every RHI and RenderGraph building block needed to solve this with **zero RHI or Vulkan backend changes**: sampleable `D32Sfloat` depth, exact `inverseRelativeProjection` world-position reconstruction, `CameraUniform` carrying directional sun lighting, spherical-harmonic sky irradiance (`irradianceSh[9]`), and scene fog, plus the post-opaque/pre-transparent HDR RenderGraph insertion pattern proven by [Spec 0274](../specs/0274-projected-ground-decals.md).

## Goals

- Author one core Vulkan 1.0 Slang shader (`shaders/water_surface/water_surface.slang`, logical ID `"water_surface"`) requiring zero external textures and zero RHI/Vulkan backend changes, combining:
  - Exact per-pixel depth occlusion (`fragCoord.z > sceneDepth` discard) against opaque terrain, bridge piers, rocks, and characters.
  - Depth-based Beer-Lambert underwater absorption and shallow-to-deep color grading (`shallowColor` → `deepColor`) plus silky shoreline edge feathering.
  - Depth-rejected screen-space underwater refraction (refraction rays that hit above-water foreground occluders fall back cleanly to unperturbed UVs without smearing).
  - Automatic depth-difference shoreline and obstacle foam with animated shore-wash bands and dual-octave procedural foam noise (automatically tracking dynamic tide level changes!).
  - Animated analytical 4-octave directional flow normal ripples + optional subtle vertex wave swell on a static `64 × 64` unit XZ tessellated plane (`uint16` indices).
  - Physically based Schlick Fresnel blending with SH sky reflection (`camera.irradianceSh`), GGX directional sun specular sparkle (`camera.directionalLights[0]`), and scene fog (`camera.fog`).
- Insert an optional `water_surfaces` RenderGraph pass in `Renderer::drawFrame()` strictly **after opaque lighting and `projected_decals`** and strictly **before `TAA`, `DoF`, `DeferredBlend`/late transparent composite, `Bloom`, and `output_transform`** on both Forward and Deferred paths — ensuring submerged riverbed decals refract naturally under water while smoke, tracers, and water splashes composite cleanly *over* water, and costing **0 passes, 0 draws, 0 B VRAM** when unused.
- Add `atlantis::runtime::WaterHost` (bounded to `16` concurrent water surfaces) integrated into both `RuntimeApplication::runFrame()` and `frame_capture.cpp` (`CaptureFramePng`).
- Expose additive C ABI v1.15 (`atlantis_rt_set_water_surfaces`) and non-breaking managed `IGameContext.Water` (`IWaterView`, `LiveWaterView`, `HeadlessWaterView`) with **`0 B` steady-state managed allocation** (`GC = (0, 0, 0)`).
- Validate via CPU unit tests, headless Vulkan GPU tests under Fatal-VVL (`VVL_HITS = 0`), existing image regressions and Bistro Release gate (zero regression when inactive), and downstream adoption in `Tidefront V0.4 Ebbtide Harbor`.

## Non-Goals

- Arbitrary non-planar or custom-mesh water geometries (e.g., curved waterfalls or user-authored heightfield rivers — v1 supports oriented rectangular tessellated water planes, sufficient for oceans, harbors, estuaries, lakes, and pools; custom water meshes can later reuse the same shader/pass).
- Screen-space raymarched reflections (SSR) or per-water-body planar reflection render passes (existing `PlanarReflectionInput` remains independent; v1 uses SH sky reflection + GGX sun specular to keep GPU cost `< 0.4 ms` on both desktop and Android).
- Buoyancy physics, CPU wave-height readback, or dynamic wake/ripple simulation render targets.
- `.ascene` grammar changes, authoring `WaterSurface` ECS components, or Editor gizmos (v1 delivers the per-frame immediate-mode runtime/gameplay path mirroring `IDecalView`/`IHudView`).
- Linux build/CI support (excluded in Phase 1 per [AGENTS.md](../../AGENTS.md#phase-1-constraints-do-not-silently-expand-these)).

## Requirements

### Functional

- **R1 — Water Surface Shader, Static Tessellated Plane & Normative GPU Layouts:**
  - `shaders/water_surface/water_surface.slang` is declared in `shaders/CMakeLists.txt` with logical ID `"water_surface"`, `UNIFORM_STAGES vertex+fragment`, `SAMPLER_COUNT 2`, `VERTEX_PUSH_BYTES 80`, `FRAGMENT_PUSH_BYTES 80`, `VERTEX_STORAGE_BUFFER`, `FRAGMENT_STORAGE_BUFFER_COUNT 1`, and groups `core runtime android`.
  - Set 0 descriptor bindings reuse existing RHI slots with zero RHI/Vulkan backend modifications:
    - `binding 0` (`Vertex | Fragment`): `CameraUniform`
    - `binding 1` (`Fragment`): pre-water HDR `sceneColor` (`bindTexture(1, *inputHdr, linearSampler)`)
    - `binding 2` (`Fragment`): scene opaque `depthImage` (`bindDepthTexture(2, depthTarget, nearestSampler)`)
    - `binding 9` (`Vertex`): `StructuredBuffer<WaterSurfaceGpuRecord> waterRecordsVert`
    - `binding 10` (`Fragment`): `StructuredBuffer<WaterSurfaceGpuRecord> waterRecordsFrag`
  - Normative GPU layouts (enforced by `static_assert`):
    - `WaterSurfacePushConstants` (`80 B`): `float4x4 inverseRelativeProjection` (`64 B`), `float2 inverseExtent` (`8 B`), `uint32_t firstInstance` (`4 B`), `uint32_t flags` (`4 B`).
    - `WaterSurfaceGpuRecord` (`176 B`, std430 16-byte aligned): `float4x4 surfaceToWorld` (`64 B`), `float4 shallowColorAndDepth` (`16 B`), `float4 deepColorAndOpacity` (`16 B`), `float4 foamColorAndIntensity` (`16 B`), `float4 absorptionAndFoam` (`16 B`: `depthAbsorption`, `foamDepthMeters`, `foamScale`, `shoreWashSpeed`), `float4 waveParams` (`16 B`: `waveScale`, `waveStrength`, `waveSpeed`, `vertexWaveAmplitude`), `float4 flowAndOptics` (`16 B`: `flowDirX`, `flowDirZ`, `refractionStrength`, `fresnelBias`), `float4 lightingAndTime` (`16 B`: `roughness`, `sunSpecularStrength`, `timeSeconds`, `edgeFadeDepth`).
  - Static geometry: unit XZ plane `[-0.5, +0.5]^2` tessellated into `64 × 64` cells (`4,225` `Float3` vertices, `24,576` `uint16` CCW `+Y`-facing indices), rendered with `CullMode::None`, `hasDepthAttachment = false`, `depthTestEnabled = false`, `depthWriteEnabled = false`, `HdrFormat::Rgba16Float`, and `ColorBlendMode::AlphaBlend`.
  - Fragment shading behavior:
    - Samples opaque depth at `int3(int2(fragCoord.xy), 0)`; discards if `fragCoord.z > sceneDepth` (exact occlusion behind opaque terrain, bridges, rocks, and characters).
    - Reconstructs underwater world position from `sceneDepth` (`isSky = sceneDepth >= 1.0`, falling back to synthetic deep thickness `50.0 m` over sky).
    - Computes `waterDepth = max(0.0, surfaceWorldPos.y - underwaterWorldPos.y)` and `rayThickness = max(0.0, length(surfaceWorldPos - underwaterWorldPos))`.
    - Evaluates deterministic analytical 4-octave directional flow wave height/gradient for world normal perturbation `N`.
    - Evaluates screen-space refracted UV with depth-occlusion rejection (falling back to unperturbed UV when refracted pixel depth `< fragCoord.z`).
    - Applies Beer-Lambert underwater attenuation (`exp(-depthAbsorption * rayThickness)`), shallow-to-deep color grading, shoreline depth-difference foam + shore-wash bands, Schlick Fresnel (`fresnelBias`), SH L0+L1 sky reflection (`camera.irradianceSh`), GGX sun specular highlight (`camera.directionalLights[0]`), shoreline edge feathering (`edgeFadeDepth`), and scene fog (`camera.fog`).

- **R2 — RenderGraph `water_surfaces` Pass (`Atlantis Renderer` — Forward & Deferred):**
  - New header `src/renderer/include/atlantis/renderer/water_surfaces.h` (and `src/renderer/src/water_surfaces.cpp`) defines `WaterSurfaceGpuRecord`, `WaterSurfacePushConstants`, borrowed `WaterSurfacesInput` (`hdrTarget`, optional `blendContinuation`, `copyPipeline`, optional `blendCopyPipeline`, `waterPipeline`, `linearSampler`, `depthSampler`, `gridVertexBuffer`, `gridIndexBuffer`, `instanceStorageBuffer`, `pushConstants`, `instanceCount`), and grid geometry / recording helpers.
  - `FrameRenderParams` adds trailing default `const WaterSurfacesInput* waterSurfaces = nullptr;`.
  - When `waterSurfaces == nullptr || waterSurfaces->instanceCount == 0`, `Renderer::drawFrame()` declares **zero** water passes/resources and executes the existing Forward/Deferred RenderGraph bit-identically.
  - When active (`waterSurfaces->instanceCount > 0`):
    - Runs strictly **after** opaque lighting AND strictly **after `projected_decals`** (if active), and strictly **before** `TAA`, `DoF`, `DeferredBlend`/late transparent composite, `Bloom`, and `output_transform` on both Forward and Deferred paths.
    - Reads `postResource` (`ShaderRead`) and `depthResource` (`ShaderRead`), writes `water_hdr` (`ColorAttachmentOutput`): copies `*postColor` via `copyPipeline`, then issues one `drawIndexedInstanced(24576, instanceCount, 0, 0, 0)` call. Updates `postResource`/`postColor`.
    - On the Forward path, if `hasTransparentDraw` is true and neither `temporal->composition` nor `depthOfField->continuation` already provides a late transparent composite, reuses the unified late transparent pass (`water_blended_composite` / `decal_blended_composite`, using whichever continuation target is provided so only **one** late transparent copy pass ever executes even when both decals and water are active).
    - `FrameDrawStats::mainPassDrawCalls` increments by `1` when water surfaces draw.

- **R3 — Runtime `WaterHost`, Lazy GPU Resources, Frustum Culling & Capture Parity:**
  - `atlantis::runtime::WaterHost` (`src/runtime/include/atlantis/runtime/water_host.h`, `src/runtime/src/water_host.cpp`) manages:
    - Atomic per-frame submission (`kMaxWaterSurfaces = 16`): validates finite `position[3]`, finite `eulerRadians[3]`, strictly positive finite `halfExtents[2]`, finite non-negative color RGB / depth / foam / wave / roughness / specular / `edgeFadeDepth` parameters, `maxOpacity` / `fresnelBias` in `[0, 1]`, finite `flowDirection[2]` and `timeSeconds`. Invalid submission fails atomically without mutating active water surfaces.
    - Pure-CPU `buildPreparedRecords(primaryFrustumClip)`: composes `surfaceToWorld`, conservatively frustum-culls oriented water plane bounds (padded vertically by `vertexWaveAmplitude`), stably sorts surviving surfaces by `sortOrder`, and packs `WaterSurfaceGpuRecord`s.
    - Lazy GPU initialization: allocates static `64 × 64` grid VB/IB, water pipeline, copy/blend-copy pipelines, host-visible storage buffer, `waterHdrTarget`, and optional Forward `blendContinuation` HDR target **only** when `>= 1` water surface is submitted (`0 B` when unused). Triggers `preserveSampleableDepth = true` on Forward views whenever `waterHost_.hasWaterSurfaces()`.
  - Integrated identically into `RuntimeApplication::runFrame()` and `frame_capture.cpp` (`CaptureFramePng`) so screenshots match live swapchain output.

- **R4 — Additive C ABI v1.15 (`atlantis_runtime_capi`):**
  - Bump `ATLANTIS_CAPI_VERSION_MINOR` from `14u` to `15u` (`1.15.0`), leaving all v1.0–v1.14 symbols ABI-frozen.
  - Add C11-compatible `AtlantisWaterSurface` (with leading `uint32_t struct_size`) and 1 export in `atlantis_runtime_capi.h` / `runtime_capi.cpp`:
    - `atlantis_rt_set_water_surfaces(AtlantisRuntime* rt, const AtlantisWaterSurface* surfaces, uint32_t count)` (`count == 0` clears; validates `struct_size`, count `<= 16`, and all numeric invariants before atomic commit).

- **R5 — Managed C# `Atlantis.Engine` `IWaterView` Surface:**
  - Add `src/csharp/Atlantis.Engine/WaterTypes.cs` defining `WaterSurface` (with ergonomic `CreateCoastalEstuary(...)` factory presets), `IWaterView`, `EmptyWaterView`, and `HeadlessWaterView` (pure-managed deterministic recorder for `ReplayRunner` and unit tests).
  - Extend `IGameContext` (`Interfaces.cs`) with non-breaking default property: `IWaterView Water => EmptyWaterView.Instance;`.
  - Add P/Invoke bindings in `Native/NativeMethods.cs`, `Native/NativeTypes.cs` (quarantining `sizeof(NativeWaterSurface)` per `check_csharp_rules.cmake`), and `Native/NativeRuntimeBridge.cs`, and implement `LiveWaterView` in `GameHost.cs` using a pre-allocated 16-slot scratch array flushed once per frame (`0 B` steady-state managed allocation).

### Non-functional

- **Performance:** Zero extra passes/draws/VRAM when no water surfaces are submitted (Bistro Release `--gate --json` unaffected). With 1 full-map estuary water surface at `1904×990`, GPU submission is **1 instanced draw call** (`< 0.45 ms` GPU on RX 7900 XT) and `1` C#→C++ P/Invoke crossing per frame with **`GC = (0, 0, 0)`**.
- **Memory:** `0 B` lazily when unused; when active, `1` RGBA16F HDR target (`~16 MiB` at 1080p, plus `1` optional Forward blend continuation target only if Forward + transparents + no TAA/DoF/Decals continuation), `176 B × 16 = 2.8 KiB` SSBO, and `~100 KiB` static `64 × 64` grid VB/IB.
- **Portability (within the Vulkan-only Phase 1 constraint):** Core Vulkan 1.0 only; zero new RHI or Vulkan backend code; identical on Windows and Android; zero Linux additions.
- **Module Boundaries:** `Atlantis Renderer` stays strictly `Core + RHI + RenderGraph` (`tests/renderer/module_boundary_tests.cpp`); `Atlantis Runtime` owns `WaterHost`; all `unsafe`/`sizeof` interop stays strictly inside `src/csharp/Atlantis.Engine/Native/`.

## Proposed Design

1. **Shader (`shaders/water_surface/water_surface.slang`):** Single core Vulkan 1.0 Slang vertex+fragment shader reading `CameraUniform` (b0), `sceneColor` (b1), `depthImage` (b2), and `WaterSurfaceGpuRecord` SSBO (b9/b10), implementing exact depth occlusion, depth-rejected refraction, Beer-Lambert absorption, analytical 4-octave flowing ripples, depth-difference animated shoreline foam, Schlick Fresnel SH sky reflection, GGX sun specular, and scene fog.
2. **Renderer (`water_surfaces.h/.cpp` + `renderer.cpp` + `scene_render_pipeline.*`):** Add `WaterSurfacesInput` to `FrameRenderParams`; insert `water_surfaces` strictly after `projected_decals` (or opaque lighting) and strictly before `TAA`/`DoF`/`DeferredBlend`/unified late transparent composite/`Bloom`/`output_transform`.
3. **Runtime (`WaterHost` + `RuntimeApplication` + `frame_capture.cpp`):** Implement `WaterHost` with pure-CPU validation/culling/packing + lazy GPU allocation (`0 B` when unused); share sampleable depth and late transparent continuation cleanly with `DecalHost`.
4. **C ABI v1.15 + C# `Atlantis.Engine` (`IWaterView`):** Add `AtlantisWaterSurface` and `atlantis_rt_set_water_surfaces`, plus `WaterTypes.cs` and zero-alloc `LiveWaterView` / `HeadlessWaterView`.

## Architectural Impact

Yes — this spec adds a new linear-HDR RenderGraph pass (`water_surfaces`) inside `Renderer::drawFrame()` across Forward and Deferred paths (strictly ordered after `projected_decals` and before transparent draws), adds a Runtime-owned immediate-mode `WaterHost`, bumps the public C ABI minor version (`1.13.0 → 1.15.0`), and adds a non-breaking default property (`IGameContext.Water`) in `Atlantis.Engine`. No RHI or Vulkan backend interface changes are required.

- **ADR:** [ADR 0318 — Water Surface RenderGraph Pass and Additive C ABI v1.15](../adr/0318-water-surface-rendergraph-pass-and-capi-v1-15.md) (`Accepted`; extends [ADR-0022](../adr/0022-minimal-renderer-public-api-and-resource-ownership.md), [ADR 0237](../adr/0237-renderer-scene-pipeline-and-view-orchestration-boundary.md), [ADR 0246](../adr/0246-runtime-capi-and-managed-engine-host-boundary.md), and [ADR 0311](../adr/0311-projected-ground-decals-rendergraph-pass-and-capi-v1-13.md)).

## Alternatives Considered

1. **Implementing water as a special `MaterialKind` inside the standard `Blend` transparent pass:** Rejected because `Blend` draws cannot sample the scene's own `HdrColorTarget` (`sceneColor`) or `depthTarget` inside the same render pass without a Vulkan layout hazard, making depth-based Beer-Lambert absorption, underwater refraction, and automatic depth-difference shoreline foam impossible.
2. **Adding a `WaterSurface` ECS component to `.ascene` v8 in this slice:** Rejected for the same decoupling reason recorded in [ADR 0311](../adr/0311-projected-ground-decals-rendergraph-pass-and-capi-v1-13.md) — avoids coupling scene-schema fingerprinting and Editor serialization before the runtime rendering contract is proven; a future authoring component can feed the exact same `WaterSurfacesInput`.
3. **Using `VK_IMAGE_LAYOUT_DEPTH_STENCIL_READ_ONLY_OPTIMAL` dual attachment + sampling instead of fragment `fragCoord.z > sceneDepth` discard:** Rejected because Atlantis RHI currently distinguishes `DepthAttachmentReadOnly` and `ShaderRead` as distinct `ResourceState` transitions; performing exact `fragCoord.z > sceneDepth` discard with `hasDepthAttachment = false` achieves identical occlusion with zero RHI/Vulkan backend changes and zero cross-driver layout risk.

## Testing & Verification Plan

- **CPU Unit Tests (`R1, R3, R4, R5`):**
  - `tests/runtime/water_host_tests.cpp`: atomic invalid-input rejection (NaN/Inf, negative extents, out-of-range opacity/fresnel, `> kMaxWaterSurfaces`), `surfaceToWorld` matrix composition, frustum culling inclusion/exclusion, `sortOrder` deterministic ordering, and `WaterSurfaceGpuRecord` / `WaterSurfacePushConstants` layout invariants.
  - `tests/renderer/module_boundary_tests.cpp` & `tests/renderer/scene_render_pipeline_tests.cpp`: verify `Atlantis Renderer` remains `Core + RHI + RenderGraph` only and zero-water defaults are untouched.
  - `tests/runtime/capi/capi_header_c11_test.c` & `tests/runtime/capi/runtime_capi_tests.cpp`: verify C11 cleanliness, `ATLANTIS_CAPI_VERSION_MINOR == 14`, struct-size validation, rejection of invalid water descriptors, and valid set/clear round-trip.
  - `tests/csharp/Atlantis.Engine.Tests/Program.cs`: verify `HeadlessWaterView` recording, `WaterSurface.CreateCoastalEstuary`, `IGameContext.Water` default compatibility, and `EmptyWaterView` no-op safety.
- **Headless Vulkan GPU Integration Tests (`R1, R2, R3`):**
  - New `tests/vulkan_backend/water_surface_gpu_tests.cpp` running under Fatal Vulkan Validation Layers (`VVL_HITS = 0`):
    - **Depth gradient & shoreline foam (Forward & Deferred parity):** Render a sloped opaque seabed passing through a horizontal water plane; verify shallow pixels show shoreline foam + bright shallow tint, deep pixels attenuate toward `deepColor`, and above-water terrain pixels remain untouched (`fragCoord.z > sceneDepth` occlusion).
    - **Animated ripple determinism:** Render identical water at `t = 0.0 s` vs `t = 2.5 s` and verify pixel difference (ripples animate) while two renders at `t = 2.5 s` are bit-identical.
    - **Submerged decal + above-water transparent smoke compositing:** Combine a Spec 0274 `projected_decal` on the submerged riverbed + `water_surface` + an above-water `Blend` quad; verify decal is tinted/submerged beneath water while the above-water `Blend` quad composites cleanly *over* water on both Forward and Deferred.
    - **Zero-water identity:** Verify empty water submission produces bit-identical output and zero extra draws.
- **Image Regression & Performance Gate (`R2`):**
  - Existing `tests/image_regression/` goldens pass with zero re-captures.
  - Bistro Release performance gate (`--gate --applies` and `--gate --json`) confirms zero regression when unused.
- **Downstream Validation (`Tidefront V0.4 Ebbtide Harbor`):**
  - Replace the static opaque water slab with `context.Water.AddSurface(...)` synced to the live 240 s `Sim.WaterY` tide level and `Sim.SimTime`, verifying animated ripples, shoreline & bridge-pier foam, shallow turquoise South Ford visibility at low/rising tide, submerged decals, `VVL_HITS = 0`, and `GC = (0, 0, 0)`.

## Risks & Open Questions

- **Simultaneous `DecalHost` + `WaterHost` Forward `blendContinuation` target ownership:** When both projected decals and water surfaces are active on a Forward view with transparent meshes and no TAA/DoF, `Renderer::drawFrame()` must execute only **one** late transparent continuation pass (after `water_surfaces`) so transparent smoke/tracers composite over *both* decals and water without paying for two HDR copies. `DecalHost` and `WaterHost` will allow `Renderer` to pick `waterSurfaces->blendContinuation` preferentially when both are active, and `RuntimeApplication` only requests `needBlendContinuation = true` for `WaterHost` when water is active (passing `needBlendContinuation = false` to `DecalHost` on frames where water is active, saving an extra 16 MiB HDR target!).
- **High-angle grazing refraction artifacts near screen edges:** Refracted UVs are clamped to `[0.5 * inverseExtent, 1.0 - 0.5 * inverseExtent]` and attenuated smoothly near viewport margins so grazing rays never pull border smear artifacts.

## Out of Scope / Future Work

- Arbitrary curved mesh / river-spline water surfaces.
- Screen-space raymarched reflections (SSR) and dynamic shoreline wake/ripple simulation buffers.
- Scene-authored persistent `WaterSurface` ECS component in `.ascene` / Editor.
- Renderer native automatic mesh LOD (the follow-up `MeshLodGroup` Spec — companion spec).
