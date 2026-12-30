# Spec 0360: Variable-Penumbra PCSS Soft Shadows, Foliage Backlit SSS & Water Rain Ripples (C ABI v1.43)

- **Status:** Approved | **Author:** slmao | **Created:** 2026-12-30
- **Plan:** [Plan 0360](../plans/0360-pcss-soft-shadows-foliage-sss-and-water-rain-ripples.md) | **ADR:** [ADR 0394](../adr/0394-zero-pass-pcss-foliage-sss-and-water-rain-ripples.md) (`Accepted`)

## Summary

Adds three zero-pass, zero-VRAM, opt-in P1 surface-realism upgrades driven through a single `24 B` C ABI `v1.43` struct (`AtlantisSurfaceRealismV1`) packed exclusively into existing reserved shader uniform/record slots (`CameraUniform` stays `14,816 B`, `WaterSurfaceGpuRecord` stays `240 B`, `+0` passes, `+0` shaders, `0 B` VRAM, bit-identical `169/169` goldens when off):

1. **Metric Variable-Penumbra PCSS Directional Soft Shadows (`directional_shadow.slang`):** Replaces flat fixed-radius 5×5 Tent PCF when `shadowSoftnessTan > 0` with an 8-tap rotated Vogel blocker search (early-out `1.0` when unoccluded), metric cascade-consistent penumbra width $r_{\text{texels}} = d_{\text{occluder}} \cdot \tan(\theta) / \text{texelWorldSize}$, and 16-tap interleaved-gradient-noise rotated Vogel PCF with per-tap geometric RPB. Grounded contacts stay crisp; tall structures and tree crowns cast soft, distance-widening penumbras.
2. **Two-Sided Foliage Backlit Subsurface Scattering (`resolve.slang`, `foliage_scatter.slang`):** Uses the existing G-Buffer foliage class tag (`isDeferredFoliageClass(payload.a)`, classes 5/6/7) and `skyAtmosphere.cloudParams1.w` (`foliageTranslucency`) to add view-aligned backlit chlorophyll transmission + wrapped diffuse translucency modulated by CSM/cloud visibility across trees, bushes, and scattered grass tufts.
3. **Analytical Water Rain Ripples (`water_surface.slang`, `water_host.cpp`):** Packs `waterRainIntensity` into `WaterSurfaceGpuRecord::planarAndCausticsParams.w` to evaluate a 2-layer distance-faded jittered Voronoi expanding concentric ring micro-normal field + subtle splash roughness/micro-foam on all water surfaces during rain/storm weather.

## Goals / Non-Goals

- **Goals:** Contact-hardening distance-softened CSM shadows continuous across all 4 cascades; luminous warm-green backlit tree canopies & grass without dark backlit silhouettes; animated concentric storm raindrop ripples on rivers/harbors; `+0` passes, `+0` shaders, `+0 B` UBO/VRAM growth; Windows, Linux `lavapipe`, and Android `arm64-v8a` parity; `0 B` steady-state managed/native allocation; bit-identical `169/169` goldens when off.
- **Non-Goals:** Separate full-screen shadow-denoiser pass (TAA handles rotated IGN dithering naturally); per-material custom SSS LUT textures or translucent thickness maps (deferred to a dedicated skin/foliage material spec); scene-file `.scene.txt` serialization or Editor Inspector authoring.

## Requirements

- **R1 — Zero-Growth Uniform/Record Packing (`+0 B` UBO, `+0 B` Water Record):**
  - `DirectionalShadowCascadeData::params[2]` (`z`) = `pcssLightRadiusTan` (`[0.0, 0.15]`, `0.0` = exact legacy 5×5 Tent PCF).
  - `DirectionalShadowCascadeData::params[3]` (`w`) = `pcssMaxPenumbraTexels` (`[1.0, 12.0]`, default `6.0` when active, `0.0` when off).
  - `SkyAtmosphereData::cloudParams1[3]` (`w`, previously reserved) = `foliageTranslucency` (`[0.0, 2.0]`, `0.0` = off).
  - `WaterSurfaceGpuRecord::planarAndCausticsParams[3]` (`w`, previously reserved) = `waterRainIntensity` (`[0.0, 2.0]`, `0.0` = off), written per frame in `WaterHost::prepareForFrame(...)` from `DynamicLightHost`.
- **R2 — Shader Evaluation & Exact Off-Identity (`+0` VS, `+0` FS, `+0` CS):**
  - **PCSS (`shaders/common/directional_shadow.slang`):** Add optional `float2 screenPixel = float2(0.0, 0.0)` to `computeShadowFactor(...)` (passed `position.xy` from `resolve.slang`, fallback world-XZ hash elsewhere). When `camera.shadowCascadeParams.z <= 0.0`, execute existing 5×5 Tent PCF verbatim. When `> 0.0`, run tile-clamped 8-tap rotated Vogel blocker search with RPB -> immediate `1.0` early-out if `blockerCount == 0` -> metric penumbra `clamp(max(receiverDepth - avgBlocker, 0) * depthSpan * lightTan / max(texelWorld, 1e-4), 0.75, maxTexels)` -> 16-tap rotated Vogel PCF with RPB.
  - **Foliage SSS (`shaders/deferred_opaque_probe/resolve.slang`, `shaders/foliage_scatter/foliage_scatter.slang`):** When `isDeferredFoliageClass(payload.a)` and `camera.skyAtmosphere.cloudParams1.w > 1e-4`, evaluate backlit transmission `(pow(saturate(dot(view, -normalize(light + normal * 0.45))), 3.2) * 0.72 + saturate(dot(-normal, light) * 0.65 + 0.35) * 0.28)` scaled by chlorophyll-warmed `surface.baseColor`, `(1 - metallic)`, `foliageTranslucency / pi`, and `lerp(0.25 * cloudVis, 1.0, shadow)` (works even when `ndotl == 0`). Apply matching backlit + cloud-shadow term on Forward `foliage_scatter.slang`.
  - **Water Rain Ripples (`shaders/water_surface/water_surface.slang`):** When `rec.planarAndCausticsParams.w > 1e-4`, evaluate 2-layer jittered Voronoi expanding concentric ring wave slopes faded cleanly by `1 - smoothstep(18, 95, camDist)`, adding directly to `normalSlope` plus subtle `rippleExtraRoughness` and fresh-drop impact sparkle specks.
- **R3 — Runtime Host, C ABI `v1.43` & C# `Atlantis.Engine`:**
  - Add `SurfaceRealismSettings` (`shadowSoftnessTan`, `shadowMaxPenumbraTexels`, `foliageTranslucency`, `waterRainIntensity`) with atomic validation + `setSurfaceRealism` / `clearSurfaceRealism` (cleared on `clearAll()`) on `DynamicLightHost` and `RuntimeApplication`; wire into live frames, `frame_capture.cpp`, `WaterHost::prepareForFrame`, and TAA `temporalContent` digest (only when active so off-digest is unchanged).
  - Bump `ATLANTIS_CAPI_VERSION_MINOR = 42u`; add `AtlantisSurfaceRealismV1` (`24 B` C11 POD, `struct_size` + `flags == 0` validated), `atlantis_rt_set_surface_realism`, `atlantis_rt_clear_surface_realism` (`v1.13`–`v1.41` untouched).
  - Add C# `SurfaceRealismSettings` (`.Off`, `.ClearDay`, `.GoldenDusk`, `.StormRain`), `ILightView.SetSurfaceRealism` / `ClearSurfaceRealism`, `HeadlessLightView`, and `NativeRuntimeBridge` (`SupportsSurfaceRealism => _abiMinor >= 43u`, `0 B` steady-state alloc).

## Architectural Impact

Zero changes to RHI, Vulkan Backend, RenderGraph, Asset System, World, Authoring, Editor, `CameraUniform` byte size (`14,816 B`), `WaterSurfaceGpuRecord` byte size (`240 B`), or shader counts. Pure additive C ABI `v1.43`. Rationale in [ADR 0394](../adr/0394-zero-pass-pcss-foliage-sss-and-water-rain-ripples.md).

## Verification & Risks

- **Tests:** `spirv-val --target-env vulkan1.0` + `atlantis_shader_system_tests`; `light_host_tests` & `water_host_tests` (validation/clear/record slot); new Fatal-VVL GPU test (`tests/vulkan_backend/surface_realism_gpu_tests.cpp`) verifying off-identity, PCSS contact-hardening vs far-occluder penumbra softening, backlit foliage SSS luminance boost vs non-foliage invariance, animated water rain ripple normal/specular modulation across timestamps, and exact bit-identical clear; C11 `v1.43` + `project_model` `1.43.` + C# `surface-realism` (`0 B` alloc); `169/169` image regressions bit-identical; live Tidefront V0.10h Dusk/Storm/Noon visual verification under Fatal VVL.
- **Risks:** PCSS 8+16 taps on shadowed cascade pixels add ALU/texture cost vs 9-Gather Tent PCF (mitigated: immediate `1.0` early-out on unoccluded pixels skips all 16 filter taps across open sunlit terrain; strictly opt-in via `shadowSoftnessTan > 0`, expected `< 0.4 ms` at 1080p).
