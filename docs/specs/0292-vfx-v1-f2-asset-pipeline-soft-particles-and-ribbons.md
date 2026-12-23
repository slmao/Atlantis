# Spec 0292 — VFX System V1 (F2): `type=vfx` Asset Cooking & Catalog Pipeline, Flipbook Frame Blending, Depth Soft Particles & CPU Ribbon/Trail

- **Status:** Draft (Pending Human Review)
- **Author:** AI Agent (per user directive referencing `D:\Atlantis_VFX_V1_Plan.md` and `D:\Atlantis_VFX_Coediting_Demo.html`)
- **Date:** 2026-12-23
- **Related Specs:** Spec 0047 (Asset Catalog), Spec 0274 (Projected Decals), Spec 0281 (Water Surface), Spec 0291 (VFX System V1 F0 + F1)
- **Related ADRs:** ADR 0327, [ADR 0328](../adr/0328-vfx-catalog-cooking-depth-soft-particles-and-cpu-ribbon-trails.md)
- **Related Plan:** [Plan 0292](../plans/0292-vfx-v1-f2-asset-pipeline-soft-particles-and-ribbons.md)

## 1. Problem

Spec 0291 (VFX V1 F0 + F1) delivered the core `.avfx` v1 binary program, deterministic 60 Hz CPU evaluator, hardware-instanced sprite rendering (`Billboard` & `StretchedBillboard`), `VfxHost`, C ABI v1.19, and the co-authoring toolchain (`Atlantis.Vfx.Authoring`, `Atlantis.Vfx.Cli`, `Atlantis.Mcp`, `VfxEditorWindow`).

Four concrete gaps remain before production games (such as Tidefront) can replace ad hoc mesh FX with authored, catalog-managed VFX assets:

1. **No formal `type=vfx` build-time asset cooking or catalog loading.** Games currently must embed or pass raw `.avfx` bytes rather than referencing a catalog-tracked `AssetGuid` cooked deterministically from committed `*.vfx.json` authoring sources by `atlantis_asset_cooker` and `atlantis_add_vfx_asset()`.
2. **Hard flipbook cell stepping.** Multi-cell sprite atlases currently step discretely from cell `N` to `N+1`, producing visible strobing on slow smoke/fire flipbooks.
3. **Hard opaque-geometry intersections.** Smoke puffs and ground splashes clipping into walls or floors show sharp linear intersection creases because `vfx_particle.slang` has no linear view-space depth fade against opaque scene geometry.
4. **No continuous Ribbon / Trail emitter.** Moving projectiles, sword slashes, and wake trails require a fixed-capacity ring-buffer ribbon with minimum-segment sampling, cumulative arc-length UVs, camera-parallel fallback, and teleport segment breaking.

## 2. Goals & Non-Goals

### Goals
- **R1 — `.avfx` v2 (Backward-Compatible Decode) & Native `.vfx.json` Cooking (`Atlantis::AssetSystem`, `atlantis_asset_cooker`):**
  - Extend `VfxEmitterProgram` and `.avfx` schema to version `2` (while keeping `decodeVfxArtifact()` 100% backward-compatible with `.avfx` schema `1` bytes) carrying `flipbookBlend`, `softFadeMeters`, `VfxRenderMode::Ribbon`, and ribbon parameters (`ribbonMaxPoints`, `ribbonMinSegmentDist`, `ribbonTeleportDist`, `ribbonUvTileLength`, `ribbonWidth`).
  - Add Core-only native `parseVfxSource()` (strict self-contained JSON reader matching `atlantis.vfx/1` output from C# `Atlantis.Vfx.Authoring`), `VfxMetadata` (`.avfx.meta.txt` sidecar), `cookVfx()`, and `loadVfxProgram()` inside `Atlantis::AssetSystem`.
  - Add `CatalogAssetType::Vfx` (`type=vfx`), `atlantis_asset_cooker --kind=vfx`, and `atlantis_add_vfx_asset()` in `src/asset_system/CMakeLists.txt`. Commit reference `assets/vfx/impact_metal.vfx.json` and `assets/vfx/ribbon_trail.vfx.json` registered in `assets/asset_catalog.txt` and `assets/CMakeLists.txt`.
  - Keep `atlantis.remote/1` wire protocol (`AssetConnection`, `codec_vectors.jsonl`, ADR-0106) unchanged in F2 (`AssetHost` cleanly skips `CatalogAssetType::Vfx`).
- **R2 — Flipbook Frame Blending (`vfx_particle.slang`, `VfxEvaluator`, `VfxHost`):**
  - Expand `VfxParticleInstance` cleanly from 64 B to 80 B (`loc 6`: `float4 nextUvAndParams = {nextU0, nextV0, blendFactor, softFadeMeters}`).
  - When `flipbookBlend == true` on a multi-cell atlas, cross-fade smoothly between adjacent flipbook frames in the fragment shader; when `false` or 1x1, keep `blendFactor == 0` with zero second texture fetch.
- **R3 — Depth Soft Particles (`vfx_particle_soft.slang`, `vfx_ribbon_soft.slang`, RenderGraph `vfx_soft_particles` pass):**
  - Add an optional, zero-overhead-when-unused linear-HDR RenderGraph pass `vfx_soft_particles` that runs after transparent draws and before bloom/output-transform **only** when `vfxParticles->hasSoftVfx()` is true.
  - Sample opaque scene depth (`ResourceState::ShaderRead`, binding 2) without a depth attachment (`hasDepthAttachment = false`), performing exact fragment occlusion (`if (fragCoord.z >= sceneDepth) discard;`) and linear view-space depth fade `saturate((linearSceneZ - linearParticleZ) / softFadeMeters)`.
  - Add the single missing `DepthAttachmentReadOnly -> ShaderRead` barrier entry in `src/vulkan_backend/src/resource_state_mapping.cpp` (zero RHI interface changes; Core Vulkan 1.0; Android-compatible; Fatal `VVL=0`).
  - Automatically degrade cleanly to hardware depth-tested hard particles (recording `softParticlesDegraded = true` in `VfxRuntimeStats`) if a caller provides a non-sampleable depth target; wire `preserveSampleableDepth` in `RuntimeApplication` and `frame_capture.cpp` whenever `vfxHost_.hasSoftVfx()` is true.
- **R4 — CPU Ribbon / Trail Emitter (`VfxRenderMode::Ribbon`, `vfx_ribbon.slang`, `vfx_ribbon_soft.slang`):**
  - Implement bounded ring-buffer trail history per `Ribbon` emitter in `VfxEvaluator` at fixed 60 Hz: minimum-distance / max-interval sampling, teleport distance break (`ribbonTeleportDist`), cumulative arc-length UVs (`ribbonUvTileLength`), age-tapered `sizeOverLifeLut` & `colorOverLifeLut`, `Drain` smooth tail fadeout, and `Kill` immediate clear.
  - Tessellate camera-facing triangle strips purely on CPU per view (`VfxHost::buildPreparedViewCpu`) with zero-length skip and camera-parallel normal fallback; support both hard (`drawBlends`) and soft (`vfx_soft_particles`) PremultipliedAlpha & Additive ribbons, and coexist cleanly with `WaterSurface` & `ProjectedDecal`.
- **R5 — Runtime Catalog Loading, Additive C ABI v1.19 & Co-Authoring Parity:**
  - Add `VfxHost::registerProgramFromCatalog(...)`, `RuntimeApplication::registerVfxProgramAsset(AssetGuid)`, additive C ABI v1.19 `atlantis_rt_vfx_register_program_asset(rt, const AtlantisGuid* asset_guid, uint32_t* out_program_handle)` and `soft_particles_degraded` stat reporting, and C# `IGameContext.Vfx.RegisterProgramAsset(AssetGuid)`.
  - Extend `Atlantis.Vfx.Authoring`, `Atlantis.Vfx.Cli`, `Atlantis.Editor.Model`, and Avalonia `VfxEditorWindow` with `softFadeMeters`, `flipbookBlend`, `Ribbon` render mode + `ribbon_trail` template, and byte-exact `.avfx` v2 compilation matching C++ `encodeVfxArtifact`. Keep `Atlantis.Mcp` closed 8-tool tier and zero new NuGet dependencies.

### Non-Goals
- Static Mesh particles (`VfxRenderMode::Mesh`), two-point `Beam`, plane collisions, entity-socket auto-attachment, and GPU compute simulation (reserved for F3–F5).
- Changing `atlantis.remote/1` wire DTOs or `AssetConnection` (`ADR-0106` stays untouched).
- Linux build/CI targets, second graphics backends, or RHI public interface changes.

## 3. Architectural Impact

- **ADR Required:** [ADR 0328](../adr/0328-vfx-catalog-cooking-depth-soft-particles-and-cpu-ribbon-trails.md).
- **Module Boundaries Preserved:**
  - `Atlantis::AssetSystem` remains `Atlantis::Core`-only (strict self-contained JSON parser in `vfx_source.cpp`, zero external dependencies).
  - `Atlantis::RHI` public API is **unchanged** (`0` new enums or methods); `Atlantis::VulkanBackend` adds only one 6-line `DepthAttachmentReadOnly -> ShaderRead` barrier mapping in `resource_state_mapping.cpp`.
  - `Atlantis::Renderer` remains Window/Platform/Swapchain-independent and routes all GPU work strictly through `RenderGraph`.
  - `Atlantis.Mcp` retains its closed 8-tool `vfx.*` set and pinned zero-extra-NuGet policy.
- **Zero Overhead When Unused:** When no active emitter uses `softFadeMeters > 0` or `Ribbon`, `vfx_soft_particles` pass is omitted, soft HDR targets/ribbon buffers are never allocated (`0 B`), and existing F1/golden frames remain unchanged.

## 4. Verification Criteria

1. **C++ AssetSystem:** `.avfx` v2 round-trip, `.avfx` v1 backward-compatible decode, `.vfx.json` native parser & cooker round-trip, `CatalogAssetType::Vfx` catalog assembly, and `module_boundary_tests` pass.
2. **C++ Runtime CPU:** Flipbook fractional frame blending math, Ribbon trail sampling / teleport break / camera-parallel fallback / `Drain` & `Kill` determinism, `softParticlesDegraded` fallback, and catalog GUID registration pass.
3. **Vulkan GPU (Fatal `VVL=0`):** Forward & Deferred parity for:
   - Depth soft particle wall intersection (strictly lower alpha near opaque wall with `softFadeMeters > 0` vs hard edge `0`).
   - Flipbook 2x2 frame blending (cross-faded yellow at fractional `0.5` vs pure red when `flipbookBlend = false`).
   - Curved CPU Ribbon trail rendering (visible smooth strip) + Water Surface + VFX coexistence.
4. **Live Runtime C ABI v1.19 & Headless Capture:** `atlantis_rt_vfx_register_program_asset` loads cooked `impact_metal` and `ribbon_trail` from the build catalog, steps, and renders cleanly (`VVL=0`).
5. **C# / Editor / MCP / Policy:** `.avfx` v2 byte-for-byte parity between C++ and C#, `ribbon_trail` authoring/simulation/CLI/MCP tests, C# `RegisterProgramAsset` headless & live tests, and zero NuGet/rules violations.
6. **No Regressions:** Existing golden image tests (`[fog]`, `[integrated_showcase]`, `[transparency]`, `[bloom]`, `[cutout]`, `[projected_decal]`, `[water_surface]`) pass unchanged.
