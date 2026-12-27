# Spec 0336: Foliage Double-Sided Transmission, VFX Particles & Height Fog WorldProbe GI (Wave 14B)

- **Status:** Approved
- **Author:** AI Agent
- **Approved:** 2026-12-27 (joint Spec 0336 + ADR 0370 + Plan 0336 review)
- **Target Phase:** Phase 1
- **Architectural Impact:** Yes — [ADR 0370](../adr/0370-foliage-gbuffer-class-volumetric-fog-and-vfx-probe-gi.md)
- **Related Plan:** [Plan 0336](../plans/0336-foliage-vfx-and-fog-worldprobe-gi.md)
- **Prerequisite:** [Spec 0325](0325-water-and-transparent-surface-gi.md), [Spec 0335](0335-specular-gi-svgf-denoiser-and-dynamic-emissive-linkage.md)

## Problem Statement

After Wave 12A ([Spec 0325](0325-water-and-transparent-surface-gi.md)) extended real-time GI to water and transparent PBR meshes, three scene elements in Deferred GI mode (`ProbeWorld` / `ProbeHybrid` / `ProbeSurfel`) remain disconnected from local bounce illumination:
1. **Double-sided foliage (`mirrorBackfaceNormal == On`, `MaterialAlphaMode::Mask`):** Receives diffuse GI only from its front-facing normal `N`, leaving shaded leaf undersides dark and losing warm translucent back-lit canopy bounce.
2. **Height / atmospheric fog (`camera.fog.density > 0`):** Blends toward a uniform constant `camera.fog.color`, leaking bright outdoor sky haze inside dark enclosed interiors and ignoring local red/green/warm GI color bleed.
3. **VFX sprites, soft particles, ribbons, 3D mesh particles & GPU compute particles (`shaders/vfx_*`):** Ambient lighting samples only global sky SH (`evaluateIrradianceSH`) or a hardcoded cool-blue fallback `(0.08..0.24)` under `blackSky`, detaching smoke, dust, and debris from shadowed interiors and colored GI rooms.

## Goals

- Deliver energy-conserving back-face translucent GI transmission on double-sided `Mask` foliage with **0 extra G-Buffer MRTs, 0 extra push-constant bytes, 0 new shaders, and +0 B VRAM**.
- Deliver dual-cascade `WorldProbe` (Near 16 m + Far 64 m) volumetric GI in-scattering for height fog across opaque Deferred Resolve, Water GI, Transparent PBR GI, and VFX GI with **+0 B VRAM** and **0.000 ms** cost when `camera.fog.density == 0`.
- Deliver dual-cascade `WorldProbe` GI ambient & fog lighting across all 6 VFX shader types (`vfx_particle`, `vfx_particle_soft`, `vfx_ribbon`, `vfx_ribbon_soft`, `vfx_mesh`, `vfx_gpu_particle`) via 6 fragment-only `windows_deferred` variants (**+0 VS, +6 FS, +0 CS, +0 Android, +0 B VRAM**).
- Keep `DiffuseGiMode::Legacy`, `SSGI`, Forward path, Android manifest (`65/0`), and `168/168` goldens bit-identical.

## Non-Goals

- Volumetric raymarched froxel fog or shadow-mapped god-rays.
- Specular GI reflections on VFX sprites/ribbons or subsurface scattering on thick opaque meshes (`mirrorBackfaceNormal == Off`).
- Changes to RHI, Vulkan Backend, RenderGraph core, `PbrPushConstants`, C ABI, C# SDK, Editor UI, `atlantis.remote/1`, or Android runtime.
- GI Quality Tiers (`Off / Low / Medium / High` — deferred to Wave 14C).

## Requirements

- **R1 — Foliage Double-Sided Back-Face GI Transmission:**
  - `deferred_frame.cpp` encodes `material.mirrorBackfaceNormal()` (invariant: `PbrDirectLit` + `Mask` + normal map per `material.cpp`) into existing `RGBA16F` `payload.a` integer `materialClass`: `1.0 -> 5.0`, `2.0 -> 6.0`, `4.0 -> 7.0` in both single-draw and instanced/skinned opaque paths.
  - `shaders/deferred_opaque_probe/records.slang` defines `isDeferredFoliageClass(float)` and `baseDeferredMaterialClass(float)`. All 7 `payload.a` consumers (`resolve.slang`, `surfel_spawn.comp.slang`, `screen_probe_update.comp.slang`, `specular_gi_trace.comp.slang`, `specular_gi_compose.slang`, `ssgi_deferred_inputs.slang`, `ssgi_compose.slang`) normalize via `baseDeferredMaterialClass()`, guaranteeing bit-identical `Legacy` and `SSGI` output.
  - Under `#if PROBE_DIFFUSE_GI`, `resolve.slang` evaluates a zero-loop 1-probe back-hemisphere `WorldProbe` lookup along `-normal` (`evaluateWorldProbeBackfaceFast`) only when `isDeferredFoliageClass(payload.a) && receivesGi`, blending `blendedIrr = lerp(blendedIrr, backIrr.rgb, kFoliageTransmission * backIrr.a)` (`kFoliageTransmission = 0.35`, exact uniform-furnace conservation `L -> L`, zero VGPR spill on non-foliage pixels).
- **R2 — Volumetric Height Fog WorldProbe GI In-Scattering:**
  - `shaders/diffuse_gi/roma_common.slang` adds pure Vulkan 1.0 helpers:
    - `evaluateWorldProbeVolumetricDualCascade(probeParamsBuf, probeSlots, worldPos, sampleDir, backWeight)`: zero-surface-bias Near (16 m) + Far (64 m) Chebyshev-occluded trilinear probe lookup blending antipodal `sampleDir` and `-sampleDir` (`lerp(E(d), E(-d), backWeight)`).
    - `modulateFogColorWithWorldProbe(baseFogColor, giSample, skyAmb)` & `evaluateWorldProbeFogColor(...)`: normalizes by exact spherical-mean sky SH (`camera.irradianceSh[0] * 0.282095 / pi`) outdoors so unoccluded outdoor fog preserves `baseFogColor` while dark enclosed rooms suppress sky-fog leaks; under `blackSky` (`skyAmb -> 0`), modulates `baseFogColor * clamp(giRad, 0, 4)` so local colored bounce tints indoor fog. Outside the Far 64 m cascade (`giSample.a -> 0`), smoothly falls back to `baseFogColor`.
  - Applied strictly inside `if (camera.fog.density > 0.0)`: `resolve.slang` (`#if PROBE_DIFFUSE_GI`), `water_surface.slang` (`#ifdef ATLANTIS_WATER_GI` + `kWaterFlagProbeGi`), and `pbr_ibl*.slang` / `pbr_direct_lit*.slang` (`#ifdef ATLANTIS_TRANSPARENT_GI`) reuse their already-evaluated local GI irradiance via `modulateFogColorWithWorldProbe` (zero extra probe fetches or VGPR spill), while `vfx_lighting.slang` (`#ifdef ATLANTIS_VFX_GI`) queries `evaluateWorldProbeFogColor` at the ray midpoint.
- **R3 — VFX Particles, Ribbons, 3D Mesh & GPU Compute Particles WorldProbe GI:**
  - `shaders/CMakeLists.txt` declares 6 fragment-only `windows_deferred runtime` variants (`DEFINES ATLANTIS_VFX_GI=1`, `FRAGMENT_STORAGE_BUFFER_COUNT 2`: `b10 probeParamsBuf`, `b11 probeSlots`, sharing existing vertex SPIR-Vs): `deferred/vfx_particle_gi`, `deferred/vfx_particle_soft_gi`, `deferred/vfx_ribbon_gi`, `deferred/vfx_ribbon_soft_gi`, `deferred/vfx_mesh_gi`, `deferred/vfx_gpu_particle_gi`.
  - `shaders/vfx_common/vfx_lighting.slang` (`#ifdef ATLANTIS_VFX_GI`) replaces SH/hardcoded ambient with `lerp(evaluateVfxAmbientSh(N), giIrr / pi, giW)`: volumetric wrap GI (`backWeight = 0.35`, zero surface bias) for sprites/ribbons and surface `evaluateWorldProbeDualCascade` along `N` for 3D mesh particles, plus `evaluateWorldProbeFogColor` when `fogInfluence > 0`.
  - `VfxRenderInput` & VFX batch structs gain optional `giPipeline` pointers (default `nullptr`); VFX record helpers bind `giPipeline` + fragment SSBOs `b10/b11` iff `giProbeParams != nullptr && giProbeSlots != nullptr && giPipeline != nullptr`.
  - `Renderer` declares `FragmentStorageRead` on `*pwCurrProbeRes` for `DeferredBlend` (when transparent or VFX GI is active), `vfx_soft_particles`, and `vfx_gpu_particles`, passing `opaqueProbe->probeWorldGi` buffers to VFX record calls.
  - `VfxHost` loads optional GI fragment SPIR-Vs (`setGiFragmentPaths`), lazily allocates GI pipeline pools only when `prepareForFrame(..., bool enableProbeGi = false)` has `enableProbeGi == true` (`0` GI pipelines in Legacy/Forward), and `frame_capture.cpp` retains GI pipelines in `captureLook` descriptor tracking.
- **R4 — Budgets, Parity, Purity & Performance Gate:**
  - Shader manifest ceilings: `uniqueVertexSpirv <= 64` (unchanged), `uniqueVertex + uniqueFragment <= 264` (`258 -> 264`), `uniqueComputeSpirv <= 18` (unchanged), Android `65 / 0` (unchanged). All SPIR-Vs pure Vulkan 1.0 `OpCapability Shader`.
  - `168/168` golden regressions unchanged; Debug Fatal-VVL `0` errors; Android `arm64-v8a` Clang `-Werror` clean; Bistro `1920×1080` `ProbeSurfel + SpecHybrid` `gpu_span p50` delta `<= +0.10 ms` (`fog.density == 0`, zero VFX active; only Bistro's 4 foliage materials run the foliage branch).

## Proposed Design

See [ADR 0370](../adr/0370-foliage-gbuffer-class-volumetric-fog-and-vfx-probe-gi.md) for the G-Buffer `materialClass` encoding contract, volumetric dual-cascade helper invariants, and lazy VFX GI pipeline ownership.

## Architectural Impact

- Touches `Atlantis Renderer` (`deferred_frame.cpp`, `vfx_particles.h`, `vfx_particles.cpp`, `renderer.cpp`), `Atlantis Runtime` (`vfx_host.h`, `vfx_host.cpp`, `runtime_application.cpp`, `frame_capture.cpp`), and shaders (`records.slang`, `resolve.slang`, `roma_common.slang`, `vfx_lighting.slang`, `vfx_*`, `water_surface.slang`, `pbr_*`, `surfel_spawn`, `screen_probe_update`, `specular_gi_*`, `ssgi_*`, `shaders/CMakeLists.txt`).
- Recorded in [ADR 0370](../adr/0370-foliage-gbuffer-class-volumetric-fog-and-vfx-probe-gi.md). No RHI, Vulkan Backend, RenderGraph, C ABI, C# SDK, Editor, or Android changes.

## Acceptance Criteria

1. **Manifest & Purity (`tests/shader_system`):** `uniqueVS <= 64`, `totalGfx <= 264`, `uniqueCS <= 18`, Android `65/0`, all 6 `deferred/vfx_*_gi` entries resolve and pass `spirv-val --target-env vulkan1.0` (`OpCapability Shader` only).
2. **GPU & Fatal-VVL Tests (`tests/vulkan_backend`):**
   - **Foliage transmission:** Double-sided `Mask` leaf card between a bright red back-lit wall and shadowed front side receives red transmitted GI (`ProbeWorld/Surfel`) vs dark front-only opaque card; uniform furnace conserves energy (`< 2%`); `Legacy` path bit-identical.
   - **Height fog GI:** Fog inside a red-lit `blackSky` Cornell chamber tints visibly red vs green-lit chamber, and dark unlit indoor fog under bright sky suppresses outdoor sky-fog leak; `Legacy` fog unchanged.
   - **VFX GI:** Lit VFX sprite, soft particle, ribbon, 3D mesh particle, and GPU compute particle placed near a red bounce wall shift visibly warmer/redder under `ProbeWorld` GI than under `Legacy` SH/fallback; `0` Debug Fatal-VVL errors across all passes (`DeferredBlend`, `vfx_soft_particles`, `vfx_gpu_particles`).
3. **Full Gates:** Release `shader_system`, `renderer`, `vulkan_backend -L gpu`, `image_regression -L gpu` (`168/168`), `runtime/capi`, Debug Fatal-VVL, Android `arm64-v8a`, SPIR-V 1.0 purity, and Bistro `1080p` `build-prof` perf gate pass.
