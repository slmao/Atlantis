# Spec 0365: Analytic Area Light Occlusion & Soft Shadows Across Surface Cache, Volumetric Fog, and Deferred Resolve (Wave 19)

- **Status:** Approved
- **Author:** AI Agent (Wave 19 proposal)
- **Created:** 2027-01-01
- **Related Plan(s):** [Plan 0365](../plans/0365-analytic-area-light-occlusion-and-soft-shadows.md)
- **Approval:** Maintainer joint Spec+ADR+Plan sign-off (2027-01-01)
- **Related ADR(s):** [ADR 0398](../adr/0398-zero-vram-area-light-occlusion-bom-dda-and-screen-penumbra.md) (Accepted; extends [ADR 0302](../adr/0302-real-scene-local-roma-voxelization-surface-cache-and-compute-relighting.md) D3, [ADR 0376](../adr/0376-analytic-area-lights-emissive-cards-and-surfel-bent-normal.md) D2, and [ADR 0383](../adr/0383-ssbo-froxel-volumetric-fog-gi-coupling-and-inplace-compose.md) D2)

## Summary

Eliminate analytic rectangular Area Light light-bleeding and missing shadows across all three consumers—**Surface Cache** (`light_surfaces.comp.slang`, Desktop Near/Far + Android Forward Low), **Froxel Volumetric Fog** (`volumetric_fog_inject.comp.slang`, Forward + Deferred), and **Deferred Direct PBR** (`resolve.slang`)—while preserving **`+0 B` VRAM**, **`+0` SPIR-V shaders** (`67/279/21` Desktop, `89/3` Android), **`+0` RenderGraph passes**, **`4` Resolve Fragment SSBOs**, **`+0` public ABI changes**, and **`~0.000 ms` overhead** on scenes with zero Area Lights (e.g. Bistro).

## Motivation / Problem Statement

After Wave 18 ([Spec 0363](0363-pure-gi-emissive-card-nee.md) / PR #806) gave Pure GI Emissive Cards (`AffectDirect = 0, AffectGi = 1`) analytical Stokes NEE with BOM-DDA soft shadows, three shadowing gaps remain for `AffectDirect = 1` rectangular Area Lights:

1. **Unoccluded Surface Cache (`shaders/diffuse_gi/light_surfaces.comp.slang:88-93`):** Analytic `AffectDirect | AffectGi` Area Lights illuminate occluded voxels behind walls and box bases without visibility testing, causing multi-bounce GI light leaks and unshadowed reflections in `specular_gi_trace`.
2. **Unoccluded Volumetric Beams (`shaders/volumetric_fog/volumetric_fog_inject.comp.slang:101-125`):** `AffectDirect` Area Light volumetric scattering passes straight through solid walls and Cornell boxes instead of forming occluded light shafts.
3. **Unshadowed Direct Area Lights (`shaders/deferred_opaque_probe/resolve.slang:299-306`):** `evaluateAreaLightDirectPbr()` applies zero shadow attenuation, leaving Cornell C2 boxes, spheres, and interior props without direct area-light contact shadows or soft penumbras.

## Goals

- Block `AffectDirect | AffectGi` Area Light leaks through solid geometry in both Near and Far Surface Caches (Desktop & Android Forward Low) using deterministic 2-tap stratified BOM-DDA visibility over existing `bomWords`.
- Block `AffectDirect` Area Light volumetric fog beams behind solid occluders using 1-tap temporal-jittered BOM-DDA visibility over existing `bomWords` (`0.000 ms` when `areaCount == 0` or BOM unavailable).
- Deliver pixel-accurate contact shadows and variable-width soft penumbras for `AffectDirect` Area Lights in `resolve.slang` using 4-tap stratified screen-space depth marching over already-bound `depthImage`.
- Preserve all Phase 1 hard ceilings: `+0 B` resident VRAM, `67/279/21` Desktop & `89/3` Android shaders, `4` Fragment SSBOs in `resolve.slang`, `+0` RenderGraph passes, `+0` C/C# ABI or Scene `v27` edits, and Bistro `run_gi_regression.py` `6/6 PASS`.

## Non-Goals

- No new compute shadow-mask pass, shadow-atlas allocation, or 5th fragment SSBO on `resolve.slang` (off-screen direct-light wall blocking in `resolve.slang` remains out of scope for Wave 19; Surface Cache GI bounces, Specular GI reflections, and Froxel Volumetric Fog beams use full 3D world-space BOM-DDA including off-screen occluders).
- No Forward opaque direct Area Light shadowing (Forward Low has no Deferred `resolve.slang`; its Surface Cache GI receives R1 BOM-DDA occlusion automatically).
- No changes to Pure GI Emissive Card (`AffectDirect = 0, AffectGi = 1`) NEE in `surfel_light.comp.slang` (Wave 18) or Specular GI roughness tracing (deferred to Wave 20).

## Requirements

### Functional

- **R1 — Surface Cache Area Light BOM-DDA Occlusion (`light_surfaces.comp.slang`):**
  - Bind existing read-only `bomWords` at `[[vk::binding(7, 0)]]` in `diffuse_gi_light_surfaces` (`diffuse_gi.cpp`: `7 -> 8` bindings; bound to `input.bomBuffer` in `light_surfaces` and `*f.bomBuffer` in `far_light_surfaces` in `renderer.cpp`, with RenderGraph `builder.reads(..., *bomRes / *farBomRes, ComputeShaderRead)` when present).
  - When `areaCount == 0u`, perform zero BOM-DDA reads (`~0.000 ms`).
  - For each active Area Light with `(flags & (AffectDirect | AffectGi)) == (AffectDirect | AffectGi)` passing `evaluateAreaLightRangeAndSide()` and `projOmega > 1e-5`:
    - Offset origin `rayOrigin = worldPos + evalN * (1.25 * voxelH)` to prevent quantized-voxel self-shadowing.
    - Sample **2 deterministic stratified points** on the rectangle (split along the longer card axis into halves `[-1, 0]` and `[0, +1]`, jittered by deterministic `(vx, vy, vz, ai)` voxel hash so Surface Cache exhibits zero temporal flicker).
    - Discard points below receiver horizon (`dot(P_card - rayOrigin, evalN) <= 1e-4`), normalizing visibility over above-horizon taps (`1.0` if 0 above horizon on a grazing sliver).
    - Trace `traceBomDdaBounded(bomWords, center, halfExtents, n, wpc, rayOrigin, sDir, 48u)` when `tLimit = dist - 1.5 * voxelH > 0.25 * voxelH`; a hit with `hit.status == kTraceHit && hit.tWorld < tLimit` occludes (`0.0`).
    - Multiply `evaluateAreaLightSurfaceIrradiance()` by `vis`.

- **R2 — Volumetric Fog Area Light BOM-DDA Beam Occlusion (`volumetric_fog_inject.comp.slang`):**
  - Reserve `kVolFogFlagHasBom = 1U << 5` in `volumetric_fog.h` and `volumetric_fog_common.slang`; add read-only `[[vk::binding(8, 0)]] StructuredBuffer<uint> bomWords;` (`volumetric_fog.cpp`: `8 -> 9` bindings).
  - Extend `VolumetricFogResources::prepareFrame(..., bool hasBom = false)` (defaulted for source compatibility); `SceneRenderPipeline::prepareLiveView()` sets `hasBom = activePw && activePw->useSurfaceCache && activePw->bomUploaded`.
  - In `renderer.cpp` (`volumetric_fog_inject`), declare `if (pwBomRes) builder.reads(volInjectPass, *pwBomRes, ComputeShaderRead)` and bind `activeProbeWorldGi && activeProbeWorldGi->useSurfaceCache ? activeProbeWorldGi->bomBuffer : vf.dummyWorldSlotBuffer` to binding 8.
  - Inside `volumetric_fog_inject.comp.slang` step 3 (`AffectDirect` Area Lights): when `(flags & kVolFogFlagHasBom) != 0u`, pick 1 target point `P_card` on the rectangle (temporal IGN-jittered `(u, v)` when `temporalBlend > 0.0` for smooth temporal penumbra shafts; deterministic center `(0, 0)` when `temporalBlend == 0.0`) and trace `traceBomDdaBounded(bomWords, nearCenter, nearHalf, n, wpc, worldPos, sDir, 48u)` when `dist > 1.5 * cellH`. If `hit.status == kTraceHit && hit.tWorld < dist - 1.5 * cellH`, attenuate that light's froxel scattering to `0.0`.

- **R3 — Deferred Direct Area Light Stratified Screen-Space Soft Shadows (`resolve.slang`):**
  - Add `evaluateAreaLightScreenShadow(AreaLightGpu light, float3 worldPosition, float3 normal, float2 fragPixel, uint lightIdx)` in `shaders/deferred_opaque_probe/resolve.slang` (under `#if PROBE_DIFFUSE_GI`, consuming already-bound `depthImage`).
  - Only execute for Area Lights with `(flags & kAreaLightFlagAffectDirect) != 0u` that pass `evaluateAreaLightRangeAndSide()` (back-facing/out-of-range lights and `areaCount == 0` scenes perform `0` depth samples).
  - Evaluate **4 stratified quadrants** (`2×2` sub-rectangles on `[-halfW, +halfW] × [-halfH, +halfH]`) jittered by deterministic spatial IGN (`fragPixel`, `lightIdx`, quadrant index).
  - For each above-horizon tap (`dot(P_q - worldPosition, normal) > 1e-4`), march `12` jittered depth steps along the view-clipped segment `startWorld -> startWorld + dir * min(dist * 0.94, 8.0)` (`startWorld = worldPosition + normal * (0.02 + 0.0008 * viewDist)`), checking `depthImage` with adaptive ray-travel thickness `thick = clamp(0.16 + 0.32 * travelDist, 0.16, 2.2)`, depth bias `max(0.015, 0.002 * rayZ)`, and smooth `2%` screen-edge fade.
  - Multiply `evaluateAreaLightDirectPbr(...)` by the averaged above-horizon visibility (`vis in [0, 1]`), guaranteeing `1.0` on unoccluded surfaces and smooth variable-width penumbras behind boxes, spheres, and interior geometry.

### Non-functional

- **Performance:** `python tools/perf/run_gi_regression.py --mode full` passes (`6/6`) on RX 7900 XT 1080p; Bistro (0 Area Lights) `gpu_span_ms p50` and `light_surfaces` / `volumetric_fog_inject` / `deferred_opaque_resolve` timings stay within noise (`~0.000 ms` delta). Cornell C2 (active Area Lights, `1280x720` / `1920x1080`) remains smooth real-time with bounded worst-case taps (`2` BOM-DDA/voxel, `1` BOM-DDA/froxel, `4 × 12` depth taps/pixel per visible light).
- **Memory & Ceilings:** `+0 B` VRAM across all GI and Volumetric Fog tiers; `67/279/21` Desktop & `89/3` Android shaders; `4` Fragment SSBOs in `resolve.slang`; `0` Fatal VVL errors; `0` NaN/Inf pixels.

## Proposed Design

1. **Shared BOM-DDA Shadow Helper (`shaders/diffuse_gi/roma_trace.slang`):** Add compact helper `traceAreaLightBomShadow(bomWords, center, halfExtents, n, wpc, origin, targetPt, tMargin, maxSteps)` returning `0.0` (occluded) or `1.0` (visible), shared cleanly by `light_surfaces.comp.slang` and `volumetric_fog_inject.comp.slang`.
2. **Surface Cache (`light_surfaces.comp.slang`, `diffuse_gi.cpp`, `renderer.cpp`):** Extend descriptor layout to 8 bindings (`binding 7 = bomWords`), add RenderGraph BOM reads on Near/Far light passes, and multiply step 2b area-light irradiance by 2-tap stratified BOM-DDA visibility.
3. **Volumetric Fog (`volumetric_fog.{h,cpp}`, `volumetric_fog_common.slang`, `volumetric_fog_inject.comp.slang`, `scene_render_pipeline.cpp`, `renderer.cpp`):** Add `kVolFogFlagHasBom`, extend `inject` descriptor layout to 9 bindings (`binding 8 = bomWords`), wire `hasBom` + RenderGraph read, and gate step 3 Area Light froxel injection by 1-tap BOM-DDA visibility.
4. **Deferred Resolve (`resolve.slang`):** Evaluate `evaluateAreaLightScreenShadow()` for each active `AffectDirect` Area Light that passes range/side culling and multiply `evaluateAreaLightDirectPbr()` by the resulting soft visibility factor.

## Architectural Impact

Extends [ADR 0302](../adr/0302-real-scene-local-roma-voxelization-surface-cache-and-compute-relighting.md) D3 (`light_surfaces` binds read-only `bomWords`), [ADR 0376](../adr/0376-analytic-area-lights-emissive-cards-and-surfel-bent-normal.md) D2 (direct & surface-cache area-light visibility), and [ADR 0383](../adr/0383-ssbo-froxel-volumetric-fog-gi-coupling-and-inplace-compose.md) D2 (`volumetric_fog_inject` binds read-only `bomWords`), without changing module boundaries, public C/C# ABIs, VRAM budgets, shader counts, or `resolve.slang`'s 4-SSBO ceiling. Recorded in [ADR 0398](../adr/0398-zero-vram-area-light-occlusion-bom-dda-and-screen-penumbra.md).

## Alternatives Considered

- **Half-resolution Compute Area Light Shadow Mask (`area_light_shadow.comp.slang` + RGBA8 mask texture):** Rejected for Wave 19 — breaks the `21` compute shader ceiling and `279` graphics permutation ceiling, adds `2–4 MiB` VRAM, caps packed per-light visibility at 4 lights (or violates Vulkan 1.0's 4-SSBO fragment cap for 16 lights), and suffers half-res edge bleeding on thin silhouettes.
- **Unshadowed Direct Area Lights (only fixing `light_surfaces` + `volumetric_fog`):** Rejected — leaves Cornell C2 and direct interior Area Lights visibly unshadowed behind foreground boxes and props.

## Testing & Verification Plan

1. **CPU Unit Tests (`tests/renderer/diffuse_gi_tests.cpp`):** Verify `kVolFogFlagHasBom` flag packing in `VolumetricFogResources::prepareFrame()` (`hasBom = false/true`), deterministic stratified quadrant sample bounds (`[-halfW, +halfW] × [-halfH, +halfH]`), and adaptive thickness clamping.
2. **Fatal-VVL GPU Tests (`tests/vulkan_backend/surfel_gi_gpu_tests.cpp`, `tests/vulkan_backend/foliage_vfx_fog_gi_gpu_tests.cpp`):**
   - **Surface Cache + Direct Area Light Soft Shadows:** Closed room with `AffectDirect | AffectGi` rectangular Area Light and opaque mid-room baffle:
     - Unoccluded floor/wall stays bright (zero self-shadow regression on existing Section 10 / Specular softbox tests).
     - Region directly behind the baffle shows strong direct-light shadow attenuation (`occludedDirect < unoccludedDirect * 0.45`) and Surface Cache / GI bounce behind an occluding partition shows BOM-DDA attenuation (`occludedGi < unoccludedGi * 0.55`).
   - **Volumetric Fog Area Light Beam Occlusion:** Room with `AffectDirect` Area Light + Volumetric Fog + opaque baffle: froxels on the shadow side of the baffle show strongly reduced beam scattering vs lit side (`shadowBeam < litBeam * 0.45`), with `0` Fatal VVL errors and `0` non-finite pixels.
3. **Hardware Regression & Visual Verification (RX 7900 XT):**
   - `atlantis_shader_system_tests` (`67/279/21` Desktop, `89/3` Android), `atlantis_renderer_tests`, `atlantis_vulkan_backend_gpu_tests` (Fatal VVL clean), `tools/perf/run_gi_regression.py --mode full` (`6/6 PASS`).
   - Cornell C2 (`AffectDirect | AffectGi`) & Cornell Area-Light Volumetric Fog before/after visual inspection verifying crisp soft penumbra shadows behind TallBox/ShortBox/spheres, clean occluded volumetric shafts, and zero regression on Cornell C3 and Bistro Exterior/Interior.

## Risks & Open Questions

- **Risk — Screen-space direct shadow misses off-screen walls in multi-room scenes:** Explicitly accepted for Wave 19 to preserve `+0 B` VRAM / `+0` shaders / `4` Resolve SSBOs; Surface Cache GI bounces, Specular GI reflections, and Volumetric Fog beams still block off-screen walls via 3D BOM-DDA.
- **Risk — Thin-receiver self-shadowing or overly aggressive thickness in `resolve.slang`:** Mitigated by `startWorld` normal offset (`0.02 + 0.0008 * viewDist`), `depthBias = max(0.015, 0.002 * rayZ)`, `t <= 0.94 * dist` light-fixture clearance, and regression verification on Cornell C2 and existing GPU tests.

## Out of Scope / Future Work

- World-space off-screen direct Area Light shadow mask for multi-room direct blockers (future opt-in Spec if required).
- Specular GI mid-roughness (`0.26..0.50`) BOM-DDA faceting elimination & SSR↔ROMA seam smoothing (Wave 20).
