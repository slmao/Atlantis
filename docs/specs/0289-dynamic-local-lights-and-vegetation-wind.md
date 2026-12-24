# Spec 0289 — Dynamic Local Point/Spot Lights, Runtime Atmosphere Overrides, and Hardware-Instanced Vegetation Wind Sway (C ABI v1.19)

- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2026-12-24
- **Related Plan(s):** [Plan 0289](../plans/0289-dynamic-local-lights-and-vegetation-wind.md)
- **Approval:** Approved (user, 2026-12-24; Q1/Q2/Q3 confirmed as recommended)
- **Related ADR(s):** [ADR 0326](../adr/0326-dynamic-local-lights-camera-ubo-tail-and-instanced-vegetation-wind.md) (extends [ADR-0088](../adr/0088-point-light-capacity-and-uniform-budget.md), [ADR-0091](../adr/0091-height-fog-and-camera-uniform-tail.md), [ADR-0122](../adr/0122-clustered-point-light-culling.md), [ADR 0238](../adr/0238-shader-variant-governance-specialization-constants-and-manifest.md), [ADR 0288](../adr/0288-hardware-instanced-static-mesh-rendering.md), [ADR 0318](../adr/0318-water-surface-pass-and-capi-v1-15.md), [ADR 0320](../adr/0320-renderer-native-mesh-lod-groups-and-capi-v1-17.md), [ADR 0325](../adr/0325-project-pbr-map-roles-neutral-ibl-occlusion-and-masked-backface-normals.md))

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Exposes two high-impact runtime rendering capabilities to C ABI v1.19 and `Atlantis.Engine` managed games with **zero new render passes**, **zero new shader variants (`ADR 0238`)**, **zero extra draw calls**, and **0 B steady-state managed allocation**:

1. **Immediate-mode Dynamic Local Lights (Point + Spot) & Frame Atmosphere/Fog Overrides (`ILightView` / `DynamicLightHost`):** Allows games to submit per-frame dynamic point and spot lights (e.g., muzzle flashes, AT mine explosions, harbor floodlight towers, vehicle headlights, navigation buoy beacons) merged cleanly into Atlantis's existing 64-light `ClusterLightData` (`12×7×16` clustered culling) pipeline across both Forward PBR and Deferred Resolve, plus optional per-frame directional-light color/intensity/direction and height-fog overrides for smooth weather/time-of-day transitions without reloading `.ascene`.
2. **Lightweight Vertex-Shader Vegetation Wind Sway (`IWindView` / `WindHost`):** Allows games to register per-mesh wind profiles (`baseMeshGuid` inherited automatically across `MeshLodGroup` LOD0/1/2) and drive global wind direction, strength, gusting, and flutter via the existing `CameraUniform` UBO and `PbrPushConstants` (112 → 128 B universal Vulkan floor), animating hardware-instanced trees, reeds, grasses, and `Spec 0288 v15` double-sided masked ferns — together with synchronized 4-cascade CSM shadow casters — in a single draw call per mesh/material batch.

## Motivation / Problem Statement

Atlantis already has a high-performance `kMaxPointLights = 64` clustered light evaluation pipeline (`CameraUniform.pointLights[64]` + `clusterMasks[672]`) shared across Forward PBR and Deferred Resolve, as well as hardware-instanced foliage rendering with `MeshLodGroup` LODs and `v15` double-sided masked normals (`Spec 0288`). However, game modules running over `atlantis_runtime_capi` / `Atlantis.Engine` currently face three gaps:

1. **No runtime local-light submission:** `extractFrameLightingData()` only extracts static `world::Light` components baked into `.ascene`. Managed games cannot spawn transient combat lights (muzzle flashes, blasts, fires) or toggle/aim floodlights and vehicle headlights at frame rate without mutating scene authoring documents.
2. **No spot-light cone attenuation or live fog/sun color modulation:** `PointLightGpu` only models omnidirectional spheres, and camera `fog` / directional `color` & `intensity` remain fixed at `.ascene` load time — preventing dynamic dusk/storm/night transitions.
3. **Static vegetation:** Coastal trees, reeds, ferns, and grasses (`Spec 0288 v15`) are completely frozen even during stormy weather with animated water waves (`Spec 0281`), because vertices have no lightweight GPU wind displacement path compatible with hardware instancing and CSM shadows.

## Goals

- Provide an immediate-mode, frame-atomic, zero-allocation steady-state `ILightView` (`IGameContext.Lights`) and C ABI v1.19 API (`atlantis_rt_set_dynamic_lights`, `atlantis_rt_set_atmosphere_override`) supporting up to `64` combined static + dynamic local lights (both **Point** and **Spot** cones) with deterministic priority/overflow handling and full Forward + Deferred clustered shading parity.
- Keep `CameraUniform` strictly within Vulkan's guaranteed `16,384`-byte `maxUniformBufferRange` floor (`13,648 → 14,704` B; `14,720` B with `planarScreenToUv` — `1,664` B spare on desktop and Android) with compile-time `static_assert` and live `slangc` reflection cross-checks.
- Provide a mesh-GUID-keyed `IWindView` (`IGameContext.Wind`) and C ABI v1.19 API (`atlantis_rt_wind_set_global`, `atlantis_rt_wind_register_mesh_profile`, `atlantis_rt_wind_unregister_mesh_profile`) that displaces foliage vertices smoothly in `PbrDirectLit` primary geometry (Forward, Deferred, non-instanced, and Spec 0247 instanced) and synchronized CSM shadow casters (`instanced_shadow.slang`), preserving zero root detachment (`localPos.y <= heightAnchor => disp = 0`), per-instance phase variation, and **zero extra draw calls**.
- Preserve **100% bit-identical output** on all existing scenes and image-regression goldens when dynamic lights, atmosphere overrides, and vegetation wind are unused (`spotCones[i].packedCones == 0`, `windStrength == 0`, `windAmplitude == 0`).

## Non-Goals

- Adding local shadow maps for every dynamic point/spot light (Atlantis's existing single `localShadowPointSlot` mechanism remains unchanged; dynamic lights are non-shadow-casting by default unless a future spec extends local shadow budgeting).
- Raising `kMaxPointLights` beyond `64` or replacing `ClusterLightData` with a compute SSBO light list (deferred until a future clustered/tiled SSBO spec).
- Adding per-vertex wind weight attributes to `.amesh`, new material artifact versions (`v16+`), or wind support on GPU-skinned characters (`skinned_geometry.slang`) or `PbrClearcoat`/`PbrSheen`/`PbrAnisotropic` materials (`PbrSheenPushConstants` is already at 128 B).
- Modifying RHI, Vulkan Backend, RenderGraph, AssetSystem, Asset Cooker, glTF Importer, or Editor authoring protocols.

## Requirements

### Functional

- **R1 (CameraUniform Additive Tail — Spot Cones & Global Vegetation Wind):**
  - Append two `alignas(16)` standard-layout structs immediately after `DirectionalShadowCascadeData` (offset `13,648`) in `src/runtime/include/atlantis/runtime/scene_extraction.h` and every matching `CameraUniform` declaration in `shaders/`:
    1. `LocalLightSpotData` at offset **`13,648`** (`1,024` bytes = `64 × 16 B`): `struct alignas(16) SpotConeGpu { float direction[3]; uint32_t packedCones; } spotCones[64];`.
       - `packedCones == 0u` selects the unmodified omnidirectional point-light branch.
       - `packedCones != 0u` packs two IEEE-754 half-floats (`f16` via deterministic CPU bit-conversion, unpacked in Slang with `f16tof32`): low 16 bits = `cosOuter` (clamped `[0, 1)`), high 16 bits = `invCosSpan = 1.0f / max(cosInner - cosOuter, 1e-4f)`.
       - Spot attenuation multiplies the existing linear distance falloff by `smoothstep(0.0, 1.0, saturate((dot(-lightDir, spotDir) - cosOuter) * invCosSpan))`.
    2. `VegetationWindData` at offset **`14,672`** (`32` bytes):
       - `float directionStrengthTime[4]` = `{dirX, dirZ, strength, timeSeconds}` (normalized XZ direction; `strength == 0` disables wind globally).
       - `float params[4]` = `{gustFrequency, gustSpatialScale, flutterStrength, heightScale}`.
  - Total `kCameraUniformBufferSizeBytes == 14,704` (`+16 B` `planarScreenToUv` = `14,720 <= 16,384`).
  - Update all shader `CameraUniform` declarations and verify every offset and stride against live `slangc -reflection-json` in `tests/runtime/pbr_reflection_cross_check_tests.cpp`.

- **R2 (Runtime `DynamicLightHost` — Immediate-Mode Point/Spot Lights & Atmosphere Overrides):**
  - Add `src/runtime/include/atlantis/runtime/light_host.h` and `src/runtime/src/light_host.cpp` (CPU-only, zero GPU allocations):
    - `DynamicLightCommand`: `kind` (`Point = 0`, `Spot = 1`), `position[3]`, `range`, `color[3]` (linear HDR RGB), `intensity`, `direction[3]` (unit world dir for `Spot`), `innerConeRadians`, `outerConeRadians`, `priority`.
    - `AtmosphereOverrideCommand`: `overrideSunColorIntensity` (`bool`), `sunColor[3]`, `sunIntensity`, `overrideSunDirection` (`bool`), `sunDirection[3]`, `overrideFog` (`bool`), `fogColor[3]`, `fogDensity`, `fogHeight`, `fogHeightFalloff`, `fogMaxOpacity`.
    - Atomic validation: reject NaN/Inf, negative intensity/range, `outerCone > pi/2`, `innerCone > outerCone`, zero-length spot direction, or count `> kMaxDynamicLights (64)`, leaving prior frame state untouched on failure.
  - Merge static scene lights + dynamic lights in `RuntimeApplication::runFrame()` before `buildClusterLightData()` and `temporalContent()`:
    - Static scene lights occupy slots `0..staticCount-1` (`spotCones[i].packedCones = 0u`).
    - Dynamic lights fill remaining slots up to `kMaxPointLights = 64`, sorted deterministically by `(priority desc, distanceSqToCamera asc, submissionIndex asc)` when `staticCount + dynamicCount > 64`; excess lights are dropped cleanly without asserting.
    - When `AtmosphereOverrideCommand` flags are active, apply sun/fog overrides before shadow cascade computation, UBO upload, and `temporalContent()` digesting.
    - Clear dynamic lights and atmosphere overrides automatically on scene switch/unload so stale scene lights never leak.

- **R3 (Lightweight Vertex-Shader Vegetation Wind Sway — `WindHost`, `PbrPushConstants` 128 B & CSM Lockstep):**
  - Add `src/runtime/include/atlantis/runtime/wind_host.h` and `src/runtime/src/wind_host.cpp` (CPU-only, zero GPU allocations):
    - `GlobalWindState`: `directionXZ[2]`, `strength`, `timeSeconds`, `gustFrequency`, `gustSpatialScale`, `flutterStrength`, `heightScale`.
    - `MeshWindProfile`: `baseMeshGuid`, `amplitude` (meters, `>= 0`), `heightAnchor` (local-space root Y below which displacement is strictly `0`), `frequencyScale` (`> 0`).
    - Automatically applies a registered `baseMeshGuid`'s wind profile to every `DrawItem` referencing that mesh **or** any LOD level of a `MeshLodGroup` registered for that `baseMeshGuid`.
  - Add trailing `float windAmplitude = 0.0f; float windHeightAnchor = 0.0f; float windFrequency = 1.0f;` on `renderer::DrawItem` (default inert).
  - Append 16 bytes to `PbrPushConstants` (`112 → 128` bytes exact): `float windAmplitude; float windHeightAnchor; float windFrequency; float _windPad;` at offset `112`. (Keep `PbrClearcoatPushConstants`, `PbrSheenPushConstants`, and `PbrAnisotropicPushConstants` untouched.)
  - Add shared `shaders/common/vegetation_wind.slang` evaluating root-anchored quadratic cantilever sway + traveling per-instance gust + subtle high-frequency tip flutter (`applyVegetationWind()`), returning unmodified `worldPos` immediately when `windAmp <= 0.0 || windStrength <= 0.0`.
  - Invoke `applyVegetationWind()` in:
    - Non-instanced `PbrDirectLit` vertex shaders (`shaders/deferred_opaque_probe/record_vertex.slang`, `pbr_direct_lit*.slang`, `pbr_ibl*.slang`)
    - Hardware-instanced vertex shaders (`shaders/instanced/instanced_geometry.slang` `litPbrVertexMain` and `litPbrNormalMapVertexMain`, binding existing `CameraUniform` UBO and reading `PbrPushConstants` wind fields already pushed by `Renderer`)
    - Hardware-instanced directional shadow casters (`shaders/instanced/instanced_shadow.slang` `ATLANTIS_INSTANCED_SHADOW_CLIP` and `ATLANTIS_INSTANCED_SHADOW_MASK`, carrying 32 bytes of wind globals + mesh profile inside the existing unused push-constant headroom: `64+32 = 96 B <= 128 B` and `80+32 = 112 B <= 128 B`). In `renderer.cpp`, route any shadow caster with `windAmplitude > 0.0f` and `windStrength > 0.0f` through the 1-or-N-instance `instanced_shadow` path so even single trees cast sway-synchronized shadows with **zero** changes to non-instanced `shadow_cast.slang`!
  - Preserve Spec 0247 batching: `DrawItem` items sharing `(mesh, material)` share identical `windParams` when registered per mesh, adding **zero** extra draw calls.

- **R4 (C ABI v1.19 Additive Surface):**
  - Bump `ATLANTIS_CAPI_VERSION_MINOR` from `18u` to `19u` (`1.19.0`), preserving 100% backward compatibility with v1.0–v1.18 callers.
  - Add versioned structs (`struct_size` validated fail-closed):
    - `AtlantisDynamicLightKind` (`POINT = 0`, `SPOT = 1`)
    - `AtlantisDynamicLight`
    - `AtlantisAtmosphereOverride`
    - `AtlantisGlobalWind`
    - `AtlantisMeshWindProfile`
  - Add exported C ABI symbols:
    - `atlantis_rt_set_dynamic_lights(AtlantisRuntime* rt, const AtlantisDynamicLight* lights, uint32_t count)`
    - `atlantis_rt_set_atmosphere_override(AtlantisRuntime* rt, const AtlantisAtmosphereOverride* override_desc)` (`nullptr` clears override)
    - `atlantis_rt_wind_set_global(AtlantisRuntime* rt, const AtlantisGlobalWind* wind)`
    - `atlantis_rt_wind_register_mesh_profile(AtlantisRuntime* rt, const AtlantisMeshWindProfile* profile)`
    - `atlantis_rt_wind_unregister_mesh_profile(AtlantisRuntime* rt, const AtlantisGuid* base_mesh_guid)`

- **R5 (Managed `Atlantis.Engine` API — `ILightView`, `IWindView` & Headless Test Doubles):**
  - Add `src/csharp/Atlantis.Engine/LightTypes.cs` (`DynamicLightKind`, `DynamicLight`, `AtmosphereOverride`, `ILightView`, `EmptyLightView`, `HeadlessLightView`) and `src/csharp/Atlantis.Engine/WindTypes.cs` (`GlobalWind`, `MeshWindProfile`, `IWindView`, `EmptyWindView`, `HeadlessWindView`).
  - Expose default-interface properties `ILightView Lights => EmptyLightView.Instance;` and `IWindView Wind => EmptyWindView.Instance;` on `IGameContext` (non-breaking for existing test doubles).
  - Wire native P/Invoke wrappers in `GameHost.cs` (`NativeLightView`, `NativeWindView`) using pre-allocated stack/reusable arrays (`<= 64` lights) so steady-state frame submission performs **0 B** managed heap allocation (`GC = (0,0,0)`).

- **R6 (Verification & Regression Coverage):**
  - Pure-CPU unit tests (`tests/runtime/light_host_tests.cpp`, `tests/runtime/wind_host_tests.cpp`): validation/refusals, deterministic priority + nearest-camera truncation above 64 lights, IEEE-754 `f16` spot cone pack/unpack accuracy, `MeshLodGroup` wind inheritance, and zero-leak clear on scene reset.
  - Live `slangc` reflection tests (`tests/runtime/pbr_reflection_cross_check_tests.cpp`): exact byte offsets & sizes for `LocalLightSpotData` (`13,648`), `VegetationWindData` (`14,672`), `kCameraUniformBufferSizeBytes` (`14,704`), and `PbrPushConstants` (`128`).
  - C ABI v1.19 & managed `Atlantis.Engine.Tests` (`LightTypesTests`, `WindTypesTests`): ABI version check, `struct_size` guards, headless recorder tests, and **0 B** steady-state allocation verification (`GC.GetAllocatedBytesForCurrentThread()`).
  - Fatal-VVL (`VVL = 0`) GPU tests (`tests/runtime/dynamic_light_and_wind_gpu_tests.cpp`):
    1. Dynamic point light + directional spot light cone illuminates dark surfaces identically across **Forward IBL** and **Deferred** paths (verifying cone inside vs outside radiance delta and zero illumination outside `outerCone`).
    2. Runtime `AtmosphereOverride` visibly modulates sun radiance and height fog without scene reload.
    3. Hardware-instanced vegetation mesh with `MeshWindProfile` displaces crown vertices (`localPos.y > heightAnchor`) while keeping base vertices (`localPos.y <= heightAnchor`) fixed, matches its CSM shadow caster silhouette, and preserves 1 instanced draw call (`mainPassDrawCalls == 1`) with `VVL = 0`.
  - Full existing `atlantis_image_regression_gpu_tests` passes with **0** golden diffs (confirming inert paths are bit-identical).

### Non-functional

- **Performance:** `0` new render passes, `0` new shader variants, `0` extra draw calls; dynamic light merge + `ClusterLightData` rebuild stays `< 0.10 ms` CPU for 64 lights; vertex wind adds ~12 ALU instructions only when `windAmplitude > 0 && windStrength > 0`.
- **Memory:** `+1,056` B in the existing per-frame `CameraUniform` UBO (`13,648 → 14,704` B); `0 B` steady-state GPU or managed heap allocation per frame.
- **Portability (Vulkan-only Phase 1 — Windows & Android):** `14,720 <= 16,384` B UBO and `128 <= 128` B push constants strictly respect Vulkan 1.0 universal minimum limits (`maxUniformBufferRange = 16 KB`, `maxPushConstantsSize = 128 B`) across desktop GPUs and Android mobile Vulkan drivers.

## Proposed Design

1. **Clustered Point + Spot Unification:** Reuse `pointLights[64]` and `clusterMasks[672]` (`ADR-0122`) for both point and spot lights by storing compact 16-byte `SpotConeGpu` descriptors in a 1,024-byte `CameraUniform` tail. Every existing Forward and Deferred clustered lighting loop gains spot-light support with a single `if (spot.packedCones != 0u)` check and zero descriptor or pass churn.
2. **Immediate-Mode Host Parity (`WaterHost`/`DecalHost`/`LodHost` Pattern):** `DynamicLightHost` mirrors `WaterHost`/`DecalHost` (per-frame atomic immediate-mode submission cleared or replaced each tick), while `WindHost` mirrors `LodHost` (mesh-GUID registration at load time + lightweight per-frame `GlobalWindState` update).
3. **Zero-Variant, Zero-Split Instanced Wind:** Passing global wind in `CameraUniform` (`32 B` tail) and per-mesh wind parameters in `PbrPushConstants` (`16 B` tail, `112 → 128 B`) keeps every instanced `(mesh, material)` batch intact, avoids `ADR 0238` variant explosion, and keeps CSM shadow casters in mathematical lockstep via the existing unused push-constant space in `instanced_shadow.slang`.

## Architectural Impact

- **Public API & C ABI:** Extends `atlantis_runtime_capi.h` to **v1.19** (`5` new additive functions, `5` versioned structs) and `Atlantis.Engine` (`IGameContext.Lights`, `IGameContext.Wind`).
- **GPU Uniform & Push-Constant Layouts:** Extends `CameraUniform` (`13,648 → 14,704` B, strictly `<= 16,384` B) and `PbrPushConstants` (`112 → 128` B, strictly `<= 128` B) plus `instanced_shadow.slang` push constants (`<= 112` B).
- **Module Boundaries:** Zero new inter-module dependencies (`Renderer` remains Core + RHI + RenderGraph only; `Runtime` owns `DynamicLightHost` and `WindHost`; `AssetSystem`, `World`, `RHI`, `VulkanBackend`, `RenderGraph` remain untouched).
- **ADR:** Recorded in [ADR 0326](../adr/0326-dynamic-local-lights-camera-ubo-tail-and-instanced-vegetation-wind.md).

## Alternatives Considered

- **Separate SSBO for dynamic lights & per-instance wind:** Rejected for Phase 1 — would add a new descriptor binding across all ~20+ Forward/Deferred/Shadow pipelines, whereas `CameraUniform` already has `2,720` B of guaranteed Vulkan 1.0 headroom and `ClusterLightData` already caps clustered lights at 64.
- **Dedicated wind shader variants (`*_wind.slang`):** Rejected — violates [ADR 0238](../adr/0238-shader-variant-governance-specialization-constants-and-manifest.md) by duplicating Forward, Deferred, Instanced, and Shadow shaders when a single branchless/early-return helper in existing vertex shaders achieves identical zero-cost inertia.
- **Baking wind parameters into `.material.txt` (`source v16` / `artifact v15`):** Rejected as primary mechanism — forces re-cooking glTF/GLB assets whenever a game tunes sway amplitude per biome/LOD; runtime `MeshWindProfile` registration (mirroring Spec 0283 `LodHost`) works immediately on all existing cooked assets and can optionally be populated from a future authoring schema later.

## Testing & Verification Plan

See [Plan 0289](../plans/0289-dynamic-local-lights-and-vegetation-wind.md) Verification Checklist mapping every requirement `R1–R6` to CPU unit tests, live `slangc` reflection cross-checks, managed `.NET` zero-alloc tests, Fatal-VVL GPU Forward/Deferred/Shadow tests, existing `atlantis_image_regression_gpu_tests`, and the Bistro performance gate (`--gate`).

## Risks & Open Questions

- **Q1 (Spot-light cone packing in `CameraUniform` tail — 1,024 B):** Append `LocalLightSpotData` (`64 × 16 B`, `f16` `cosOuter` + `invCosSpan`, `packedCones == 0u` for omnidirectional point lights) + `VegetationWindData` (`32 B`) after `DirectionalShadowCascadeData`, bringing `CameraUniform` to `14,704` B (`14,720` B planar, leaving `1,664` B spare under Vulkan's 16 KB floor)? **(Recommended: yes)**
- **Q2 (Mesh-GUID `WindHost` registration + `PbrPushConstants` 128 B instead of material schema `v16`):** Register `MeshWindProfile` by `baseMeshGuid` (automatically inherited by `MeshLodGroup` LODs, matching Spec 0283 `LodHost`) and pass the 16-byte wind tuple in `PbrPushConstants` (`112 → 128` B) + `instanced_shadow.slang` push constants so **zero** new shader variants or material schemas are required? **(Recommended: yes)**
- **Q3 (Include lightweight `AtmosphereOverride` in `ILightView` / C ABI v1.19):** Expose optional per-frame directional sun color/intensity/direction and height-fog overrides alongside dynamic point/spot lights so games can transition weather/time-of-day smoothly without reloading `.ascene`? **(Recommended: yes)**

## Out of Scope / Future Work

- Multi-light local shadow atlas (shadow-casting spot/point light arrays beyond the current single `localShadowPointSlot`).
- SSBO-backed >64 dynamic light clusters.
- Per-vertex wind-weight baking in `gltf_importer` or `.amesh`, and GPU-skinned cloth/vegetation.
- Motion vectors for swaying foliage under TAA (gentle sway amplitudes `<= 0.18 m` remain crisp under existing perceptual variance-clamped TAA).
