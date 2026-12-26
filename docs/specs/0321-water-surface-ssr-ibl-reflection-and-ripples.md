# Spec 0321: Water Surface Screen-Space Reflections, IBL Sky Mirroring & Domain-Warped Ripples

- **Status:** Approved
- **Author:** AI Agent (Antigravity)
- **Created:** 2026-12-27
- **Related Plan(s):** [Plan 0321](../plans/0321-water-surface-ssr-ibl-reflection-and-ripples.md)
- **Approval:** Human maintainer joint sign-off (2026-12-27); implemented on `feat/0313-0315-terrain-water-contact-shadows`
- **Related ADR(s):** [ADR 0355](../adr/0355-water-surface-inline-ssr-cubemap-fallback-and-capi-v1-25.md)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Upgrade Atlantis's `water_surfaces` RenderGraph pass (Spec 0281) to evaluate inline Screen-Space Reflections (SSR) against the already-bound opaque depth and pre-water linear HDR color buffers, sample the scene's prefiltered environment cubemap as a crisp sky/horizon reflection fallback when IBL is active, and refine water ripples with distance-attenuated multi-octave domain warping. Expose reflection controls via an additive C ABI `v1.25` (`AtlantisWaterSurfaceV2` / `atlantis_rt_set_water_surfaces_v2`) and optional trailing parameters on `Atlantis.Engine.WaterSurface`, preserving 100% binary and visual compatibility for existing `v1.15` callers.

## Motivation / Problem Statement

`shaders/water_surface/water_surface.slang` currently computes water reflection solely from 9-band Spherical Harmonics (`evaluateShIrradiance(R)`) plus GGX sun specular:

1. Scene silhouettes overlooking rivers, lakes, and harbors (bridges, trusses, riverbank trees, cranes, buildings, hills) cast **no inverted reflection** into the water, leaving rivers looking like painted cyan glass rather than reflective water.
2. Even when an HDR skybox/environment cubemap is active in `EnvironmentLighting`, water ignores it and reflects only low-frequency SH irradiance.
3. The existing 4-sinusoid `evalWaterWave()` sums closely spaced frequencies (`0.73×..1.47×` of `waveScale`), creating visible parallel banding stripes from mid-altitude RTS cameras (`80–160 m`).
4. Critically, `water_surfaces` *already* runs post-`DeferredResolve` / post-`ProjectedDecals` with both pre-water linear HDR `sceneColor` (`binding 1`) and full-resolution opaque `depthImage` (`binding 2`) bound, and `Renderer::drawFrame()` already holds `environmentLighting` in scope — meaning inline SSR + IBL cubemap fallback requires **zero new RenderGraph passes and zero fullscreen VRAM targets**.

## Goals

- Reflect nearby and mid-range scene geometry (bridges, trees, banks, structures, sky) onto water surfaces via inline screen-space depth ray-marching against `depthImage` + `sceneColor`.
- Bind the active scene's prefiltered environment cubemap (`binding 3`) as a high-definition sky/horizon fallback whenever SSR rays miss or exit the viewport (gracefully falling back to SH irradiance when no environment is bound).
- Eliminate mid-distance parallel wave stripes via multi-octave domain-warped ripple normals with camera-distance high-frequency attenuation.
- Preserve 100% binary compatibility with C ABI `v1.15` (`AtlantisWaterSurface` / `atlantis_rt_set_water_surfaces`) and 100% bit/visual compatibility when `reflectionStrength == 0.0` (the default for legacy submissions).
- Maintain zero new RenderGraph passes, zero new fullscreen HDR targets, zero new shader manifest entries, and full Windows + Android compatibility.

## Non-Goals

- Full second-scene planar mirror rendering for water surfaces (existing `PlanarReflectionInput` remains independent for mirror floors; water SSR handles curved/multi-height rivers at `0 B` fullscreen VRAM).
- Multi-bounce specular GI or temporal SSR history accumulation on water surfaces.
- Underwater caustics projection onto opaque geometry or dynamic wake/boat-trail simulation buffers.
- Changes to RHI interfaces, Vulkan Backend descriptor set limits, or existing `v1.15` `AtlantisWaterSurface` binary layout.

## Requirements

### Functional

- **R1 — Extended `WaterSurfaceGpuRecord` & Reflection Parameters:**
  - Extend `atlantis::renderer::WaterSurfaceGpuRecord` from `176 B` to `192 B` with a trailing `std::array<float, 4> reflectionParams`:
    - `x`: `reflectionStrength` (`[0.0, 1.0]`, default `0.0` for legacy v1.15 compatibility)
    - `y`: `reflectionMaxDistance` (meters `> 0`, default `60.0f`)
    - `z`: `reflectionThickness` (meters `> 0`, default `1.2f`)
    - `w`: `reflectionDistortion` (`[0.0, 1.0]`, default `0.35f` — blends surface normal perturbation for reflection rays independently of specular micro-roughness)
  - Add matching fields to `atlantis::runtime::WaterSurfaceCommand` with finite-range validation in `WaterHost::setWaterSurfaces()` (atomic reject on invalid values, leaving previous list untouched).
  - Reserve `kWaterSurfaceFlagHasEnvironment = 1u << 0` in `WaterSurfacePushConstants::flags` (`80 B` unchanged).

- **R2 — Inline Water SSR & Prefiltered Environment Cubemap Fallback (`water_surface.slang`):**
  - Add `[[vk::binding(3, 0)]] SamplerCube environmentSampler` to `shaders/water_surface/water_surface.slang` (`sampledTextureBindingCount` increases `2u → 3u`).
  - In `recordWaterSurfaces()`, bind `environmentLighting->prefilteredEnvironment` + `environmentLighting->environmentSampler` when `environmentLighting != nullptr` (setting `push.flags |= kWaterSurfaceFlagHasEnvironment`); otherwise bind a lazy `1×1×6` RGBA8 fallback `TextureCube` owned by `WaterHost` (`24 B` VRAM, bit 0 clear).
  - When `reflectionStrength <= 0.0`: skip SSR ray-marching completely and retain existing ripple + SH reflection path (zero cost and unchanged output for legacy callers).
  - When `reflectionStrength > 0.0`:
    - Evaluate 2-band domain-warped ripple normals (medium river swells + golden-angle capillary ripples with smooth camera-distance high-frequency fade to prevent aliasing/banding).
    - Compute reflection ray from water world position `P_w` along `R = reflect(-V, N_refl)` where `N_refl = normalize(lerp(float3(0, 1, 0), N, reflectionDistortion))` and `R.y = max(R.y, 0.01)`.
    - Transform ray segment `(P_w, P_w + R * reflectionMaxDistance)` into view/clip space, clip against the camera near plane, and march `24` linear steps with Interleaved Gradient Noise jitter + `5` binary bisection refinement steps against `depthImage`.
    - Validate hits against distance-scaled depth thickness (`thickness * (1.0 + 0.08 * travelDist)`) and surface elevation (`hitWorldPos.y >= P_w.y - 0.15`) so submerged riverbed geometry never reflects onto the water surface.
    - Sample `sceneColor` at the refined hit UV, attenuate smoothly at viewport margins (outer `8%`) and near `reflectionMaxDistance`, and blend over the fallback (`hasEnvironment ? environmentSampler.SampleLevel(R, roughness * 4.0).rgb : evaluateShIrradiance(R)`) using `ssrConfidence * reflectionStrength`, then combine via Schlick Fresnel with refracted water body, GGX sun specular, and shore foam.

- **R3 — Additive C ABI `v1.25` (`AtlantisWaterSurfaceV2`):**
  - Bump `ATLANTIS_CAPI_VERSION_MINOR` from `23u` to `24u` (or share a single additive minor bump if merged jointly with Spec 0322).
  - Preserve `AtlantisWaterSurface` (`v1.15`) and `atlantis_rt_set_water_surfaces()` byte-for-byte unchanged (`reflectionStrength = 0.0`).
  - Add `AtlantisWaterSurfaceV2` (`struct_size`-validated, exact `v1.15` fields + `reflection_strength`, `reflection_max_distance`, `reflection_thickness`, `reflection_distortion`) and `atlantis_rt_set_water_surfaces_v2(AtlantisRuntime* rt, const AtlantisWaterSurfaceV2* surfaces, uint32_t count)`.

- **R4 — `Atlantis.Engine` C# SDK Parity:**
  - Append optional trailing parameters (`ReflectionStrength = 0.0f`, `ReflectionMaxDistance = 60.0f`, `ReflectionThickness = 1.2f`, `ReflectionDistortion = 0.35f`) to `Atlantis.Engine.WaterSurface`, preserving source compatibility with all existing C# callers.
  - Add `WaterSurface.CreateRiverMirror(...)` preset tuned for reflective rivers/estuaries, update `NativeMethods` / `NativeTypes` / `GameHost` to marshal to `atlantis_rt_set_water_surfaces_v2` with zero per-frame managed allocations (`0 B/tick`), and preserve `HeadlessWaterView` determinism.

### Non-functional

- **Performance:** Zero overhead when `reflectionStrength == 0.0`; `<= 0.7 ms` GPU time at `1280×720` with SSR active (24 linear + 5 binary steps with early-out on offscreen/sky/hit).
- **Memory:** `24 B` lazy fallback cubemap when `WaterHost` is active (`0 B` when no water surfaces are submitted); zero new fullscreen targets.
- **Portability (within the Vulkan-only Phase 1 constraint):** Pure Vulkan 1.0 Core SPIR-V (`OpCapability Shader`), zero new shader manifest entries, keeps `water_surface` in the `"android"` shader group (`63` entries unchanged by this spec alone). Zero Linux code/CI.

## Proposed Design

1. **Renderer (`src/renderer/include/atlantis/renderer/water_surfaces.h`, `src/renderer/src/water_surfaces.cpp`, `src/renderer/src/renderer.cpp`):**
   - Widen `WaterSurfaceGpuRecord` (`176 → 192 B`), add `kWaterSurfaceFlagHasEnvironment`, add `const rhi::SampledTexture* fallbackEnvironmentCube` + `const rhi::Sampler* fallbackEnvironmentSampler` to `WaterSurfacesInput`, and pass `environmentLighting` into `recordWaterSurfaces()` in `renderer.cpp`.
2. **Shader (`shaders/water_surface/water_surface.slang`):**
   - Add `binding 3` `SamplerCube environmentSampler`, `float4 reflectionParams` in `WaterSurfaceGpuRecord`, domain-warped 2-band ripple helper, and `traceWaterSsr()` helper gated on `reflectionStrength > 0.0`.
3. **Runtime & C ABI (`src/runtime/include/atlantis/runtime/water_host.h`, `src/runtime/src/water_host.cpp`, `src/runtime/capi/`):**
   - Create lazy `1×1×6` fallback `TextureCube` in `WaterHost::ensureBaseGpuResources()`, update `sampledTextureBindingCount` from `2u` to `3u`, validate reflection fields, and expose `atlantis_rt_set_water_surfaces_v2`.
4. **C# SDK (`src/csharp/Atlantis.Engine/`):**
   - Extend `WaterSurface`, `NativeTypes.cs`, `NativeMethods.cs`, and `GameHost.cs`.

## Architectural Impact

- **Yes — widens `WaterSurfaceGpuRecord` (`176 → 192 B`), adds `binding 3` `SamplerCube` to the `water_surface` shader contract, and adds C ABI `v1.25` (`atlantis_rt_set_water_surfaces_v2`).**
- Recorded in [ADR 0355](../adr/0355-water-surface-inline-ssr-cubemap-fallback-and-capi-v1-25.md) (extending ADR 0318).
- Does **not** add any RenderGraph pass, fullscreen VRAM target, or RHI/Vulkan Backend change.

## Alternatives Considered

1. **Adding a dedicated planar reflection RenderGraph pass for water:** Renders the entire scene a second time (doubling draw calls + requiring a half/full-res HDR color + depth target and single-plane restriction that breaks multi-elevation rivers/waterfalls). Inline SSR handles arbitrary water polygons/elevations at `0 B` extra fullscreen VRAM.
2. **Reusing Wave 11A `SpecularGi` compute trace (`Spec 0309`) for water:** `SpecularGi` runs only on Deferred G-Buffer opaque surfaces (before water is drawn), is Windows-only compute, and does not cover Forward or Android paths. Inline SSR inside `water_surface.slang` works across Deferred, Forward, Windows, and Android uniformly.
3. **Mutating existing `AtlantisWaterSurface` C ABI struct in place:** Would break binary compatibility with `v1.15` native/managed consumers. Rejected in favor of additive `AtlantisWaterSurfaceV2`.

## Testing & Verification Plan

- **Unit tests (C++):** `water_host_tests` covering reflection parameter validation, `192 B` `WaterSurfaceGpuRecord` layout, and legacy `v1.15` defaults; `runtime_capi_tests` covering `v1.15` backward compatibility and `atlantis_rt_set_water_surfaces_v2` `struct_size` validation.
- **Unit tests (C#):** `Atlantis.Engine.Tests` verifying `AtlantisWaterSurfaceV2` P/Invoke struct size/layout, `WaterSurface` defaults, `CreateRiverMirror`, and `HeadlessWaterView` recording.
- **Headless Vulkan GPU tests (Fatal VVL):** Extend `tests/vulkan_backend/water_surface_gpu_tests.cpp` (`VVL_HITS=0`) with a bright colored pillar/bridge overhang above a water surface verifying:
  - With `reflectionStrength == 0.0`, water output matches legacy behavior (no pillar color on water).
  - With `reflectionStrength == 1.0`, the overhead pillar reflects inverted onto the water surface with measurable RGB luminance match, submerged bed beneath water does NOT false-reflect, and environment cubemap fallback tints non-hit water pixels when bound.
- **Regression & Android checks:** Existing `165/165` image regression goldens unchanged; `shader_manifest_tests` green; Android shader build clean.

## Risks & Open Questions

- **Screen-space visibility limitation:** Geometry outside the camera frustum or hidden behind foreground occluders cannot be hit by SSR and smoothly fades to the prefiltered environment cubemap / SH sky fallback (expected SSR behavior, mitigated by crisp IBL sky fallback and `8%` edge fade).
- **Open Question for Human Review:** Should `WaterSurface.CreateCoastalEstuary()` keep `ReflectionStrength = 0.0f` for backward visual parity on existing demos while introducing `CreateRiverMirror()` (or enabling `ReflectionStrength = 0.75f` opt-in)? (Recommended: keep `CreateCoastalEstuary` default `0.0f` or opt-in parameter so existing visual snapshots never shift unexpectedly, and provide `CreateRiverMirror` with `ReflectionStrength = 0.85f`.)

## Out of Scope / Future Work

- Optional secondary planar reflection override for mirror-still interior pools or off-screen overhanging architecture.
- Underwater refracted caustic patterns.
- Dynamic wake / shoreline foam splat buffers.
