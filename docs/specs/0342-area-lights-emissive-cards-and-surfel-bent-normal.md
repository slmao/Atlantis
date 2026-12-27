# Spec 0342: Local Area Lights, Emissive Cards & Surfel Bent Normal Fine Contact Occlusion (Wave 15B)

- **Status:** Approved
- **Author:** AI Agent
- **Date:** 2026-12-27
- **Joint Human Review:** Approved (owner, 2026-12-27; Deferred GI direct area lights & C ABI v1.32 confirmed; renumbered from 0341/0375/v1.31 after PR #766 merged on `main`)
- **Related:** [ADR 0376](../adr/0376-analytic-area-lights-emissive-cards-and-surfel-bent-normal.md), [Plan 0342](../plans/0342-area-lights-emissive-cards-and-surfel-bent-normal.md), [Spec 0338](0338-gi-quality-tiers.md), [Spec 0340](0340-incremental-dynamic-surface-cache-and-emissive-gi.md)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Problem

Atlantis's real-time GI stack (`ProbeWorld` / `ProbeSurfel` / `Hybrid Specular`) currently has two high-impact visual and authoring gaps:

1. **Missing Local Area Lights & Emissive Light Cards:** Runtime dynamic local lighting (`DynamicLightHost`) only supports infinitesimal `Point` and `Spot` lights. Architectural light panels, window portals, neon strips, and studio softboxes cannot produce physically broad analytical diffuse falloff, rectangular glossy specular highlights, or pure GI emissive light cards without manually authoring heavy scene meshes.
2. **Coarse Crevice / Contact Occlusion on Normal-Mapped & Off-Screen Geometry:** `ProbeSurfel` surfels already trace 16 ROMA-2Z + optional 16 stratified cosine BOM-DDA rays per update (`surfel_light.comp.slang`) with exact world hit distances (`tWorld`), yet discard directional visibility and bent-normal orientation. Consequently, tight corners, under-furniture crevices, and normal-mapped details rely solely on screen-space AO and suffer residual specular IBL leaking or flattened micro-cavity contrast where screen depth lacks occluder coverage.

## Goals

1. **Surfel Bent Normal & Fine Contact Occlusion (`R1`):** Derive temporally smoothed per-surfel bent normal (`bentN`) and local contact visibility (`bentAo`) from existing `surfel_light` rays (`+0` extra rays, `+0 B` VRAM, `+0` extra buffer fetches in `DeferredResolve`) to sharpen diffuse crevice/normal-map cavity shading and suppress corner specular IBL leaks.
2. **Local Rectangular Area Lights & Pure Emissive Cards (`R2`):** Support up to `16` runtime rectangular Area Lights / Emissive Cards (`AreaLightCommand` / `AreaLightGpu`) with:
   - Exact horizon-clipped analytical Lambertian solid-angle diffuse + Karis MRP glossy specular in `DeferredResolve` (`Low`/`Medium`/`High` GI tiers) without LUT textures or `CameraUniform` growth.
   - Multi-bounce indirect GI propagation via analytical surface-cache relighting in `light_surfaces.comp.slang` (zero direct double-counting) and pure Emissive Card voxelization via Wave 15A's zero-`waitIdle()` incremental surface-cache pipeline (`Spec 0340`).
3. **C ABI `v1.32` & `Atlantis.Engine` Integration (`R3`):** Expose `atlantis_rt_set_area_lights` in C ABI `v1.32` (`ATLANTIS_CAPI_VERSION_MINOR = 32u`) and `AreaLight` / `ILightView.SetAreaLights` in `Atlantis.Engine` with backward-compatible defaults and selective `_abiMinor >= 32u` gating.
4. **Strict Budget & Zero-Regression Discipline (`R4`):** `+0` new shaders (desktop `<= 66` VS / `<= 272` Gfx / `<= 19` CS; Android `67/0`), `+0 B` `SurfelGpu` growth, `<= 2.5 KiB` `paramsBuffer` tail for area lights, `0` Legacy Deferred (`--gate`) counter changes, `0` VVL errors, and zero static Bistro `1920×1080` regression.

## Non-Goals

- Linearly Transformed Cosines (LTC) 2D lookup textures, polygonal (`> 4` vertex) or textured area lights, or per-area-light shadow maps.
- Forward-path or Legacy Deferred (`GI == Off`) direct area-light shading (`CameraUniform` stays `14,704 B`; Legacy `deferred_resolve_0..7` bindings stay unchanged).
- `atlantis.remote/1` wire protocol, scene file schema, or `Atlantis.Editor` UI changes.

## Requirements

### R1 — Surfel Bent Normal & Fine Contact Occlusion (`+0` Rays, `+0 B` VRAM)

- Repack `SurfelGpu::irradianceAndStats.w` (`uint32_t`, replacing unread `maxRayShare`) as:
  - Bits `[0..7]`: `bentOctX8`, bits `[8..15]`: `bentOctY8` (8+8-bit octahedral `bentN` in `[0..255]`).
  - Bits `[16..23]`: `bentAo8` (local contact visibility in `[0, 1]`).
  - Bits `[24..31]`: `safeOriginConf8` (BOM safe-origin confidence in `[0, 1]`).
- `surfel_spawn.comp.slang` initializes `bentN = wGeoN`, `bentAo = 1.0`. `surfel_maintain.comp.slang` preserves bits `[0..23]` when updating `safeOriginConf` and rotates `bentN` by `body.deltaRow0..2` whenever an attached dynamic rigid body moves.
- `surfel_light.comp.slang` computes local ray visibility `v = (hit.status == kTraceHit) ? smoothstep(0.08 * contactR, contactR, hit.tWorld) : 1.0` over `contactR = clamp(3.5 * surfelRadius, 0.35, 1.50)` from its existing ROMA-2Z / cosine BOM-DDA rays, normalizes `currBentAo = visSum / normSum` and `currBentN = normalize(bentSum)` (exact `bentAo = 1.0, bentN = anchorN` on open hemispheres and whenever `constOverride >= 0.0` to preserve `< 2%` furnace conservation), and temporally EMA-integrates both alongside `finalIrr`.
- `evaluateSurfelIrradiance()` in `surfel_common.slang` outputs C¹-blended `(outBentNormal, outBentAo)` from the already-loaded `irrStats.w` (`+0` memory fetches).
- `resolve.slang` applies `(surfelBentNormal, surfelBentAo)` when `ProbeSurfel` covers a pixel (`ws > 0`):
  - Multi-bounce colored diffuse contact occlusion (`min(diffuseVis, evaluatePbrMultiBounceAo(lerp(1, bentAo, ws * 0.55), baseColor))`) plus subtle normal-map cavity alignment (`lerp(1, saturate(dot(normal, bentN) / max(dot(geoN, bentN), 0.25)), ws * (1 - bentAo) * 0.45)`).
  - Specular IBL crevice occlusion (`min(aoVis, lerp(1, bentAo, ws * 0.70))` into `evaluatePbrSpecularOcclusion`) and subtle rough-crevice `dominantDir` bending toward `bentN` (`<= 0.45 * roughness`).

### R2 — Local Rectangular Area Lights & Pure Emissive Cards

- Define `kMaxAreaLights = 16U` and 64-byte `AreaLightGpu` (`centerAndHalfW`, `rightAndHalfH`, `upAndRange`, `colorAndFlags`; front normal `N = cross(right, up)`).
  - Flags: `kAreaLightFlagTwoSided = 1u`, `kAreaLightFlagAffectDirect = 2u`, `kAreaLightFlagAffectGi = 4u`.
- Pack up to `16` `AreaLightGpu` records into slots `[2..7]` (`6 × 192 B = 1,152 B`, 3 records per `WorldProbeParams` stride) of `ProbeWorldGiResources::paramsBuffer` (and `farParamsBuffer` when Far cascade is active), storing active count `[0..16]` in `WorldProbeParams::romaInfo.z` (unused in surface-cache mode; `0` preserves exact zero-loop fast path). Total VRAM: `+1,344 B` (Near-only) / `+2,496 B` (Near+Far), `+0` new descriptor bindings.
- Provide `shaders/common/local_light_area.slang` (pure Vulkan 1.0 `OpCapability Shader`, no LUT texture):
  - **Diffuse:** Sutherland-Hodgman horizon-clipped 4-vertex rectangle Stokes vector irradiance `E = 0.5 * abs(dot(vecIrr, N)) * wRange` (`E -> pi` for full hemisphere, `E -> A / d^2` in far field, zero singularity).
  - **Specular (in `DeferredResolve`):** Karis Representative Point Method (MRP) clamped to `[-halfW, +halfW] × [-halfH, +halfH]` with solid-angle roughness widening `alpha' = saturate(alpha + sqrt(halfW * halfH) / max(2 * dRep, 1e-3))` and `(alpha / alpha')^2` normalization.
  - Smooth finite distance cutoff `wRange = pow(saturate(1 - (dClosest / range)^4), 2)` computed from closest point on the rectangle; front-side gate (`twoSided || dot(cardN, P - center) > 0`).
- **Energy-Consistent GI Coupling (Zero Double-Counting):**
  - **Analytical Area Light (`affectDirect = true`):** `DeferredResolve` (`deferred_resolve_gi_*`) evaluates direct diffuse + MRP specular; when `affectGi = true`, `light_surfaces.comp.slang` evaluates analytical direct diffuse on surface-cache voxels to drive multi-bounce WorldProbe / Surfel / Specular GI without direct double-counting.
  - **Pure Emissive Card (`affectDirect = false, affectGi = true`):** `RuntimeApplication::syncDynamicDiffuseGi()` injects the card as a synthetic emissive quad (`linearEmissive = color * intensity`, `linearAlbedo = 0`, `doubleSided = twoSided`) into `StaticVoxelSceneCache`, leveraging Wave 15A (`Spec 0340`) dirty-column incremental voxelization and zero-`waitIdle()` in-frame upload to feed Surfel GI, WorldProbe GI, and off-screen ROMA Specular GI.
- Include active area-light state in `DiffuseGiLightingSnapshot` (`areaLightDigest`) so area-light edits trigger `Continuous` GI fast adaptation.

### R3 — Runtime Host, C ABI `v1.32` & `Atlantis.Engine`

- Extend `DynamicLightHost` (`src/runtime/include/atlantis/runtime/light_host.h`) with `AreaLightCommand`, `validateAreaLight()`, `setAreaLights()`, `clearAreaLights()`, and `areaLights()`, cleared on `clearAll()` / scene reload. Validation rejects `count > 16`, NaN/Inf, `range <= 0`, `halfWidth <= 0`, `halfHeight <= 0`, `intensity < 0`, negative `color`, zero/collinear `right`/`up` (`|cross(right, up)| <= 1e-4`), or unknown flags; orthonormalizes `(right, up)` on accept.
- **C ABI `v1.32`** (`ATLANTIS_CAPI_VERSION_MINOR = 32u`):
  - `ATLANTIS_AREA_LIGHT_MAX_COUNT 16u`, `ATLANTIS_AREA_LIGHT_FLAG_{TWO_SIDED,AFFECT_DIRECT,AFFECT_GI}`.
  - 80-byte C11 blittable `AtlantisAreaLight` (`struct_size`, `flags`, `position[3]`, `range`, `right[3]`, `half_width`, `up[3]`, `half_height`, `color[3]`, `intensity`, `priority`, `reserved`).
  - `int32_t atlantis_rt_set_area_lights(AtlantisRuntime* rt, const AtlantisAreaLight* lights, uint32_t count);` (`NULL, 0` clears; invalid args leave prior list unchanged).
- **`Atlantis.Engine`:** Add `AreaLightFlags`, `AreaLight` readonly record struct, default `ILightView.SetAreaLights(ReadOnlySpan<AreaLight>)` / `ClearAreaLights()`, `HeadlessLightView` recording, and selective `_abiMinor >= 32u` P/Invoke gating in `NativeRuntimeBridge`.

### R4 — Shader, Budget & Verification Constraints

- Shader manifest counts remain strictly unchanged (`<= 66` VS, `<= 272` Gfx, `<= 19` CS, Android `67/0`); all modified `.slang` shaders validate under `spirv-val --target-env vulkan1.0` with `OpCapability Shader` only.
- Static Bistro `1920×1080` (`areaLightCount == 0`) retains zero frame-time regression (`<= +0.05 ms` `gpu_span p50`) and `<= 2.5 KiB` VRAM delta (`Low 10.31 / Medium 35.92 / High 47.93 MiB`).
- Uniform furnace conservation (`< 2%`) and black-field zero (`0.0`) remain intact across Surfel GI and Specular GI.

## Architectural Impact

- **ADR required:** [ADR 0376](../adr/0376-analytic-area-lights-emissive-cards-and-surfel-bent-normal.md).
- **Module boundaries:** Preserved (`Renderer` stays decoupled from Runtime; `DynamicLightHost` owns area-light validation/storage; `Runtime` injects pure emissive cards into `DiffuseGiVoxelizer`; `C API` stays thin over `RuntimeApplication`; `Atlantis.Engine` stays P/Invoke-only).
- **Android / Linux:** Linux headless inherits full Wave 15B; Android compiles cleanly with Clang `-Werror` and keeps `67/0` shaders unchanged.

## Acceptance Criteria

1. **Unit tests:** `DynamicLightHost` area-light validation/orthonormalization/priority sorting, `AreaLightGpu` packing/layout `static_assert` (`64 B`), `SurfelGpu` (`64 B`) unchanged, `capi_header_c11_test` (`v1.32`, `sizeof(AtlantisAreaLight) == 80`), `project_model_tests` (`1.32.`), and `Atlantis.Engine.Tests` (`HeadlessLightView` + default `ILightView` + `csharp: rules`).
2. **GPU & Debug Fatal-VVL tests:**
   - **Surfel Bent Normal & Contact AO:** Uniform furnace still `< 2%`, open floor `bentAo >= 0.90`, tight corner/under-box crevice measurably darker (`bentAo < 0.65`) and tilted away from occluder wall, with reduced corner specular IBL leak.
   - **Area Lights & Emissive Cards:** Analytical rect area light illuminates direct diffuse + elongated rectangular glossy MRP highlight + multi-bounce indirect GI in `DeferredResolve` & `light_surfaces`; pure `EmissiveCard` (`!affectDirect && affectGi`) illuminates off-screen Diffuse Surfel GI & glossy Specular GI via Wave 15A incremental upload with zero `waitIdle()`.
   - **C ABI `v1.32` live headless Deferred test:** `atlantis_rt_set_area_lights` validation, live direct + GI PNG delta, Emissive Card toggle, scene reload auto-clear, `0` VVL errors.
3. All existing suites (`shader_system`, `renderer`, `runtime`, `runtime_capi` Release & Debug Fatal-VVL, `vulkan_backend -L gpu`, `image_regression -L gpu`, `project_model`, `Atlantis.Engine.Tests`, Android `arm64-v8a` Clang `-Werror`) and Bistro `1920×1080` static zero-regression benchmark pass.
