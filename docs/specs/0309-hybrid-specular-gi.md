# Spec 0309 — Hybrid Real-Time Specular GI: Screen-Space GGX Trace + ROMA-2Z Dual-Cascade Fallback (Wave 11)

- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2026-12-25
- **Approval:** Approved (user, 2026-12-25; Q1/Q2 confirmed as recommended; renumbered `0306/0340 -> 0309/0343` on rebase onto `origin/main` `261cae15` after PRs #719–#721)
- **Related Plan(s):** [Plan 0309](../plans/0309-hybrid-specular-gi.md)
- **Related ADR(s):** [ADR 0343](../adr/0343-hybrid-half-res-specular-gi-compute-trace-and-roma-fallback.md) (extends [ADR 0294](../adr/0294-compute-shader-stage-and-rendergraph-dispatch.md), [ADR 0302](../adr/0302-compact-surface-cache-and-derivative-free-relighting.md), [ADR 0321](../adr/0321-two-cascade-packed-world-probe-ssbo-and-far-field-gi.md), [ADR 0336](../adr/0336-surfel-tile-depth-mask-culling-and-uncontaminated-spatial-filter.md))

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Wave 11 adds **Hybrid Real-Time Specular GI (`SpecularGiMode::Hybrid`)** to Atlantis's Windows Deferred pipeline, replacing distant sky-only specular IBL on glossy and metallic surfaces with physically energy-conserving local reflections:
1. **Half-Resolution GGX VNDF Screen-Space Trace (`diffuse_gi/specular_gi_trace`):** Runs after `DeferredResolve`, sampling Heitz GGX VNDF directions with spatio-temporal R2 jitter, marching `deferred_depth` with adaptive stride + 4-step bisection, reading multi-bounce previous-frame TAA HDR history (or current-frame `hdrColorTarget` on Frame 0 / disocclusion / TAA off), and applying **parallax-aware virtual-hit temporal reprojection** (`P_surf + rayDir * hitDist`) to prevent reflection ghosting during camera motion.
2. **Seamless ROMA-2Z Dual-Cascade World Fallback:** When an SSR ray misses (off-screen, behind occluders, towards-eye) or roughness is high (`>= 0.45`), continues the exact world-space GGX ray through the existing lit Near `128³` BOM-DDA surface cache (`surfaceLitRadiance`, already updated with CSM + PR #711 dynamic Spot/Point lights + `WorldPrev` multi-bounce), then Far `64³` `WorldProbe` continuation, and finally sky IBL cubemap — eliminating indoor sky-reflection leaks and off-screen blackouts. Also works with `Deferred + Legacy` (SSR + IBL fallback).
3. **Uncontaminated Roughness/Contact-Hardening Spatial Filter & Energy-Conserving Compose:** `diffuse_gi/specular_gi_filter` (`5×5` depth/normal/roughness/hitDist-adaptive bilateral filter) writes to a separate `specFiltered` buffer (preserving raw temporal history uncontaminated), and `deferred/specular_gi_compose` (1 Fragment RO SSBO `b10`, 8 sampled textures, reusing `ambient_occlusion/ao` vertex SPIR-V) applies `2×2` bilateral upsample and replaces `specIbl` strictly by `specWeight = fade(roughness) * confidence` with exact `specularVis * transmittance` coupling.

Requires **`0` RHI / Vulkan Backend / RenderGraph / `DeferredResolve` (`resolve.slang`) / Android changes**, adds **`+2` Windows-only compute SPIR-Vs + `+1` fragment-only SPIR-V** (all pure Vulkan 1.0 `OpCapability Shader`), allocates **`27.69 MiB` @ 1080p (`<= 30 MiB`, `0 B` when Off)**, and keeps **`Legacy` / `ProbeWorld` / `ProbeHybrid` / `ProbeSurfel` at `0` regression when `SpecularGiMode::Off`**.

## Motivation / Problem Statement

Waves 1–10C (`ProbeWorld` / `ProbeHybrid` / `ProbeSurfel`) solved real-time diffuse indirect lighting and dynamic light bounce, but specular indirect lighting in `DeferredResolve` remains limited to the distant sky/IBL cubemap plus a single opt-in Planar Reflection pane. On real scenes (`bistro-unity` Exterior & Interior), wet cobblestones, painted Vespa bodywork, chrome trim, bar counters, brass fixtures, and indoor metal chairs still reflect distant outdoor sky IBL instead of local walls, awnings, lamps, or dark ceilings.

## Goals

- Deliver crisp contact-hardening screen-space reflections (`roughness 0.0..0.65`) paired with seamless off-screen ROMA-2Z Near/Far surface-cache fallback (`0` sky leaks on closed dark rooms, dynamic Spot/Point bounce reflected in real time).
- Guarantee physical energy conservation (`L0` uniform furnace error `< 2%`, black-field `<= 1e-4`), parallax-accurate camera-motion stability, zero `DeferredResolve` VGPR/SSBO regression, and `0 B / 0 ms` overhead when `SpecularGiMode::Off`.
- Fit within `<= 30 MiB` dedicated VRAM @ 1080p (`27.69 MiB`, peak total `< kDeferredExtendedPeakBudget = 168 MiB`) and target `<= 1.35 ms` combined GPU time on Bistro 1080p (`build-prof`, RX 7900 XT).

## Non-Goals

- Modifying RHI, Vulkan Backend, RenderGraph, `resolve.slang`, Android builds/shaders (`63` graphics / `0` compute unchanged), or existing `165/165` image-regression goldens.
- Adding `StorageImage` compute writes or multi-mip Hi-Z texture pyramids to RHI (screen-space tracing uses adaptive stride + 4-step bisection directly on `deferred_depth`, matching Atlantis's proven zero-RHI-change pattern).
- Exposing `SpecularGiMode` in C ABI / C# SDK / `Atlantis.Editor` in this PR (tracked as Wave 11B once Bistro 1080p visuals and perf are verified — see Q2).
- Transparent-surface refraction/reflection or clearcoat dual-lobe tracing.

## Requirements

### Functional

- **R1 (Mode Control & CLI Selection — Default Off, Zero Regression).**
  - Add `enum class SpecularGiMode : std::uint8_t { Off = 0, Hybrid = 1 }` in `src/renderer/include/atlantis/renderer/diffuse_gi.h` (default `Off`).
  - Plumb `specularGiMode` through `ViewEffectsSettings`, `BootstrapConfig`, `RuntimeApplication` (`runFrame()` & `frame_capture.cpp`), and `atlantis_runtime` CLI `--specular-gi off|hybrid` (requires `--render-path deferred`; works with any `--diffuse-gi` mode including `legacy`, `probe-world`, `probe-hybrid`, `probe-surfel`).
  - When `SpecularGiMode::Off`, allocate `0` GPU resources and execute `0` Specular GI passes.

- **R2 (Half-Resolution Hybrid Trace Compute Pass — `diffuse_gi/specular_gi_trace`).**
  - Add `shaders/diffuse_gi/specular_gi_common.slang` (`SpecularGiParams` `256 B`, `uint2` packing `RGB9E5` radiance + `{f16(hitDist), u8(conf), u8(age)}`, Heitz GGX VNDF sampler, virtual-hit parallax reprojection) and `shaders/diffuse_gi/specular_gi_trace.comp.slang` (`[numthreads(8, 8, 1)]`, `16/16` compute bindings: `b0` UBO, `b1..b6` textures `depth/shading/payload/hdrColor/prevColor/skyEnv`, `b7..b9` `specParams/prevSpec/currSpec`, `b10..b15` Near/Far `worldParams/bom/colOffsets/surfStatic/surfLit/worldSlots` or tiny dummy SSBOs when Probe GI is off).
  - Early-out sky (`payload.a == 0`), unlit (`payload.a == 3`), and rough matte (`roughness > 0.85`) pixels (`confidence = 0`).
  - For glossy surfaces (`roughness < 0.45`, smoothly transitioning across `0.45..0.60`), perform adaptive 24-step screen-space ray march + 4-step bisection against `deferred_depth` with relative thickness validation and behind-surface miss rejection; fetch donor radiance from `prevColorHistory` (with `log2(depth)` validation) falling back to current-frame `sceneColor`.
  - On screen-space miss or high roughness (`>= 0.45`) when Probe surface cache is active (`hasSurfaceCache`), trace the same world-space GGX ray through Near `128³` BOM-DDA (`traceBomDdaBounded`, `<= 48` steps) → `lookupSurfaceCacheVoxel` (`surfaceLitRadiance`), with Far `64³` `evaluateNearToFarContinuationFast` on Near escape, and `confidence = 1.0` on any solid surface hit (`0.0` on pure sky escape so IBL cubemap stays untouched).
  - Perform **parallax-aware temporal reprojection** combining virtual reflected hit position (`P_surf + rayDir * hitDist`) at low roughness with surface position (`P_surf`) at higher roughness, gated by depth/normal/roughness/lightingVersion consistency and luminance neighborhood clamping; invalidate cleanly on scene generation, camera cut, or `Step` lighting change.

- **R3 (Uncontaminated Roughness/Contact-Hardening Filter & Energy-Conserving Compose).**
  - Add `shaders/diffuse_gi/specular_gi_filter.comp.slang` (`diffuse_gi/specular_gi_filter`, `[numthreads(8, 8, 1)]`, `5` bindings) reading `specHistory[curr]` and writing `specFiltered` (`3.96 MiB`): bypasses blur for mirror pixels (`roughness < 0.06` or close contact `hitDist < 0.25 m`) and applies `5×5` depth/normal/roughness-aware bilateral filtering + firefly clamping on glossy surfaces (`0.06..0.85`), leaving `specHistory` uncontaminated.
  - Add `shaders/diffuse_gi/specular_gi_compose.slang` (`deferred/specular_gi_compose`, fragment-only reusing `ambient_occlusion/ao` vertex SPIR-V, `b0` UBO, `b1..b8` textures `depth/hdrColor/surface/shading/payload/envCube/dfgLut/aoVis`, `b10` RO SSBO `filteredSpecBuf`, push constants `<= 64 B` including debug modes `Final / SpecularGiOnly / SpecularWeight / HitSource`).
  - Perform `2×2` depth/normal/roughness-aware bilateral upsample and replace `specIbl` with `lerp(specIbl, specGiRad * specAlbedo, fade(roughness) * confidence)` scaled by `specularVis * transmittance`, clamped `>= 0`. Output into `specComposition` (`Rgba16Float`), feeding `ProjectedDecals` / `WaterSurfaces` / `TAA` / `Bloom` cleanly.

- **R4 (Renderer Budget, Manifest & RenderGraph Integration).**
  - Add `SpecularGiResources` (owned inside `DeferredTargets` alongside `probeWorld`, allocated under `kDeferredSpecularGiBudget = 30 MiB` within `kDeferredExtendedPeakBudget = 168 MiB`, `27.69 MiB` @ 1080p: `2 × 3.96 MiB` `specHistory`, `3.96 MiB` `specFiltered`, `15.82 MiB` `composition`, `< 4 KiB` params/dummy SSBOs).
  - Schedule `specular_gi_trace` → `specular_gi_filter` → `specular_gi_compose` in `src/renderer/src/renderer.cpp` right after `DeferredResolve` (and before `ProjectedDecals`/`WaterSurfaces`/`TAA`) when `opaqueProbe->specularGi != nullptr`, tracking `bloomResourceBase` cleanly.
  - Declare all 3 Windows-only shaders in `shaders/CMakeLists.txt`; update `tests/shader_system/shader_manifest_tests.cpp` (`uniqueComputeSpirv <= 18`, graphics `V+F <= 229`, `uniqueVertexSpirv <= 61` unchanged, Android `63` graphics / `0` compute unchanged).

- **R5 (Verification, Fatal-VVL GPU Tests & Bistro 1080p Benchmark).**
  - Unit tests in `tests/renderer/diffuse_gi_tests.cpp`: `SpecularGiParamsGpu` layout (`256 B`), `estimateSpecularGiBudgetBytes()` (`27.69 MiB <= 30 MiB` @ 1080p, `0 B` when Off).
  - Fatal-VVL GPU test suite `tests/vulkan_backend/specular_gi_gpu_tests.cpp`:
    - Mirror metallic floor (`roughness = 0.04`, `metallic = 1.0`) reflects bright colored wall via SSR (`HitSource == SSR`, reflected chroma ratio verified).
    - Off-screen / behind-camera glowing wall reflected via ROMA-2Z BOM-DDA fallback (`HitSource == ROMA`, reflected chroma present when outside screen frustum).
    - Closed dark room occludes sky IBL (`SpecularGi` darkens glossy metal vs. sky-leaking IBL-only baseline).
    - Uniform constant-field furnace conservation (`< 2%` error), black-field strict zero (`<= 1e-4`), camera translation parallax stability (`0` NaN, `0` VVL errors), and `Deferred + Legacy + SpecularGi::Hybrid` (no Probe GI) clean fallback.
  - Bistro 1080p `build-prof` benchmark (`ProbeSurfel` vs. `ProbeSurfel + SpecularGI`) verifying `SpecularGI` delta `<= 1.35 ms`, `ProbeSurfel (SpecOff)` zero regression (`<= +0.03 ms`), and P5.34 `bistro-unity` Exterior/Interior visual capture.
  - Full gates: `23/23` GI SPIR-Vs pure `OpCapability Shader` (`vulkan1.0`), Release + Debug Fatal-VVL, `image_regression -L gpu` (`165/165`), and Android `arm64-v8a`.

### Non-functional

- **VRAM & Performance:** `27.69 MiB <= 30 MiB` @ 1080p (`0 B` when Off); combined `SpecularGI` GPU time target `<= 1.35 ms` @ 1080p (`0 ms` when Off).
- **Purity & Compatibility:** Pure Vulkan 1.0 Core SPIR-V (`OpCapability Shader`), `0` RHI/Vulkan/RenderGraph/Android changes, `0` regression on `165/165` image goldens.

## Architectural Impact

Adds an opt-in post-`DeferredResolve` Hybrid Specular GI stage (`SpecularGiResources`) reusing the existing RHI compute/SSBO/fullscreen-compose infrastructure (`ADR 0294`) and Wave 4–10 ROMA-2Z dual-cascade surface cache (`ADR 0302`, `ADR 0321`, `ADR 0336`) without increasing `DeferredResolve`'s `4/4` Fragment SSBO count or modifying RHI/Vulkan/RenderGraph; recorded in [ADR 0343](../adr/0343-hybrid-half-res-specular-gi-compute-trace-and-roma-fallback.md).

## Risks & Open Questions

- **Q1 (Post-`DeferredResolve` Compute Trace + Separate `specComposition` Pass vs. Merging into `DeferredResolve`):** Run `specular_gi_trace` / `specular_gi_filter` / `specular_gi_compose` after `DeferredResolve` (keeping `DeferredResolve` untouched at `4/4` Frag SSBOs, giving Frame-0 & TAA=OFF current-frame HDR color for SSR, and guaranteeing `0` regression when Specular GI is off) at `27.69 MiB` dedicated VRAM @ 1080p? **(Recommended: yes)**
- **Q2 (Scope Split — Wave 11A Engine + CLI First, Wave 11B C ABI / Editor Next):** Ship Wave 11A strictly scoped to the full Hybrid Specular GI rendering subsystem, `--specular-gi off|hybrid` CLI, Fatal-VVL GPU suite, and Bistro 1080p / P5.34 visual benchmark — then follow with a tiny Wave 11B PR for C ABI / C# SDK / `Atlantis.Editor` exposure once Bistro visuals & perf are locked in? **(Recommended: yes)**

## Out of Scope / Future Work

- Wave 11B: C ABI (`AtlantisRenderOptions` / v1.23), `Atlantis.Engine`, and `Atlantis.Editor` UI toggle for Specular GI.
- Multi-mip Hi-Z pyramid compute generation (if future high-res profiling warrants faster long-range SSR rays) and clearcoat dual-lobe specular GI.
