# Spec: Water & Transparent Surface GI Integration (Wave 12A)

- **Status:** Approved
- **Author:** AI Agent
- **Created:** 2026-12-27
- **Related Plan(s):** [Plan 0325](../plans/0325-water-and-transparent-surface-gi.md)
- **Approval:** Approved by human reviewer (2026-12-27, joint Spec 0320 + Plan 0320 + ADR 0354 review; renumbered `0320/0354 -> 0325/0359` on rebase onto `0e5e600b` / PRs #737–#740)
- **Related ADR(s):** [ADR 0359](../adr/0359-water-and-transparent-gi-via-shared-world-probe-and-water-ssr.md)

## Summary

Extends Atlantis's Deferred real-time GI stack (`ProbeWorld` / `ProbeHybrid` / `ProbeSurfel` + `SpecularGiMode::Hybrid`) to **water surfaces** (`water_surfaces` pass) and **alpha-blended transparent PBR meshes** (`DeferredBlend` pass) with `+0 B` extra VRAM, `0` RHI/Vulkan/RenderGraph changes, and `0` new RenderGraph passes.

## Motivation / Problem Statement

Opaque surfaces in Deferred mode receive dual-cascade `WorldProbe` / `Surfel` diffuse GI and hybrid SSR + ROMA-2Z specular reflections, while:
1. **Water surfaces** (`shaders/water_surface/water_surface.slang`) reflect only global sky SH (`evaluateIrradianceSH`) and ignore local diffuse GI on shoreline foam and shallow water scatter — causing indoor pools or shaded canals to leak flat blue sky and miss nearby buildings/piers.
2. **Transparent PBR meshes** (`MaterialAlphaMode::Blend`, e.g., glass panes, bottles, frosted windows in `DeferredBlend`) sample only global sky SH + prefiltered sky cubemap, detaching them from local bounce colors and leaking sky IBL inside enclosed rooms.

## Goals

- Deliver local real-time reflections (Water SSR) and dual-cascade `WorldProbe` (Near 16 m + Far 64 m) off-screen reflection + foam/shallow diffuse GI on `water_surfaces` in Deferred mode.
- Deliver dual-cascade `WorldProbe` diffuse GI and Chebyshev distance-moment sky-IBL occlusion + local reflection replacement on eligible `MaterialAlphaMode::Blend` `PbrDirectLit` meshes in `DeferredBlend`.
- Keep `+0 B` extra GPU buffer/texture allocations, `0` RHI/RenderGraph/C ABI/C#/Editor changes, and `100%` bit-identical behavior when `DiffuseGiMode::Legacy` + `SpecularGiMode::Off` or on the Forward path.

## Non-Goals

- Screen-space refraction or multi-layer raytraced refraction on glass meshes (depth attachment is `DepthAttachmentReadOnly` during `DeferredBlend`).
- GI on `MaterialAlphaMode::Additive`, `Unlit`, `VfxParticles`, skinned transparent meshes, or explicit `planarReceiver` surfaces (explicit planar reflections retain priority).
- Changes to `shaders/deferred_opaque_probe/resolve.slang`, Forward path, Android shader group (`65/0`), C ABI, or `atlantis.remote/1`.

## Requirements

### Functional

- **R1 (Shared Dual-Cascade WorldProbe Helpers):** `shaders/diffuse_gi/roma_common.slang` provides shared helpers evaluating Near 16 m + Far 64 m `WorldProbeSlot` diffuse irradiance `(rgb, validWeight)` and directional local reflection radiance + Chebyshev distance-moment occlusion `localOcc ∈ [0, 1]` along reflection vector `R` (`localOcc → 1` on enclosed/occluded geometry or `blackSky`, `localOcc → 0` on open sky or outside the Far cascade).
- **R2 (Water GI & Water SSR):** `water_surface_gi` (`#define ATLANTIS_WATER_GI 1`, `sampledTextureBindingCount = 3`, `fragmentStorageBufferCount = 3`: `b10 waterRecordsFrag`, `b11 probeParamsBuf`, `b12 probeSlots`) extends `WaterSurfacePushConstants.flags` (preserving Spec 0321 `bit 0` `kWaterSurfaceFlagHasEnvironment`):
  - `bit 1` (`kWaterSurfaceFlagProbeGi`, `ProbeWorld` active): dual-cascade `WorldProbe` diffuse GI on foam & shallow subsurface scatter + off-screen directional reflection & indoor sky-leak blocking over cubemap/SH fallback.
  - `bit 2` (`kWaterSurfaceFlagSpecularGi`, `SpecularGiMode::Hybrid` active): reuses Spec 0321's inline `traceWaterSsr()` (`24 + 5` steps) against already-bound `sceneColor` (`b1`) and `depthImage` (`b2`), composited over the off-screen/sky fallback.
  - `bit 3` (`kWaterSurfaceFlagBlackSky`, `blackSkyBackground`): zeros fallback sky reflection when no open sky exists.
  - When `DiffuseGiMode::Legacy` and `SpecularGiMode::Off` (or `waterGiPipeline == nullptr`), existing `water_surface` executes unchanged.
- **R3 (Transparent PBR GI in `DeferredBlend`):** Eligible `MaterialAlphaMode::Blend` `PbrDirectLit` non-skinned, non-planar meshes drawn in `DeferredBlend` while `ProbeWorld` GI is active bind lazily cached per-`(Material, localShadow, omitEnvSpecular)` pipelines (`deferred/probe_gi/{,local_shadow/}<stem>`, `fragmentStorageBufferCount = 2`: `b10 probeParamsBuf`, `b11 probeSlots`), replacing diffuse sky SH with dual-cascade `WorldProbe` diffuse GI and blending prefiltered sky IBL with local `WorldProbe` directional reflection weighted by `localOcc`. Energy conservation under a uniform furnace (`constantOverride = L`) holds within `< 2%`.
- **R4 (RenderGraph Barriers & Live/Capture Parity):** `Renderer` declares `FragmentStorageRead` dependencies on the active `WorldProbe` probe buffer for both `water_surfaces` and `DeferredBlend` (zero redundant barriers vs. `DeferredResolve`, `0` VVL hazards). Live views and `frame_capture` share the same path automatically.

### Non-functional

- **Performance:** Zero overhead when `Legacy + SpecOff` or when no water/transparent meshes exist. On Bistro 1080p (`ProbeSurfel + SpecHybrid`), `DeferredBlend` delta `<= +0.15 ms`; `water_surfaces` GI pass `<= 0.45 ms` @ 1080p full-screen water.
- **Memory:** `+0 B` extra GPU buffers/textures (borrows existing `ProbeWorld` buffers and already-bound water HDR/depth targets).
- **Portability:** Pure Vulkan 1.0 Core SPIR-V (`OpCapability Shader` only); `+0` vertex SPIR-Vs (`<= 62`), `+0` compute SPIR-Vs (`<= 18`), `+21` Windows-deferred fragment SPIR-Vs (`<= 254` total graphics SPIR-Vs), Android shader group unchanged (`65/0`).

## Proposed Design

- **Water (`water_surfaces`):** Add optional `waterGiPipeline` on `WaterSurfacesInput` (populated lazily by `WaterHost` from `deferred/water_surface_gi`) and optional GI SSBO/flags arguments on `recordWaterSurfaces()`. `Renderer` binds `waterGiPipeline` whenever `probeWorldGi != nullptr || specularGi != nullptr` (falling back to `specularGi->dummyStorageBuffer` for `b11/b12` when only SSR is active).
- **Transparent PBR (`DeferredBlend`):** Add `BlendGiPipelineCache` on `SceneRenderView` and optional `std::span<rhi::Pipeline* const> blendGiPipelines` on `DeferredFrameInput`. `SceneRenderPipeline` populates one cached GI pipeline per distinct eligible `Blend` `PbrDirectLit` material (preserving `localShadow`, `omitEnvironmentSpecular`, `AlphaBlend`, `depthWriteEnabled = false`, and one-descriptor-write-per-pipeline VVL invariant) and bypasses instancing for those GI-blended items so `drawOne` binds `b10/b11`.

## Architectural Impact

- **Yes — Additive Fragment Shader Variants & Borrowed GI Bindings:** Recorded in [ADR 0359](../adr/0359-water-and-transparent-gi-via-shared-world-probe-and-water-ssr.md) (extends ADR 0294, ADR 0306, ADR 0318, ADR 0343, ADR 0355). No module boundary, RHI, Vulkan Backend, RenderGraph, C ABI, or Android runtime changes.

## Alternatives Considered

1. **Full BOM-DDA / Surface-Cache tracing inside `water_surface` and `pbr_ibl`:** Requires 4+ additional fragment SSBOs (exceeding the 4-slot Vulkan 1.0 fragment RO SSBO cap alongside `waterRecordsFrag`), increases VGPR pressure on `pbr_ibl`, and adds high cost on overlapping glass. Rejected in favor of zero-extra-VRAM `Water SSR` + `WorldProbe` dual-cascade irradiance & distance-moment occlusion.
2. **Depth-copying `depthResource` for glass SSR in `DeferredBlend`:** Costs an extra full-res depth target + copy pass and breaks multi-layer transparent depth semantics. Deferred to future refraction work.

## Testing & Verification Plan

- **Shader Manifest & SPIR-V Audit:** `tests/shader_system` verifies `<= 62` vertex, `<= 254` graphics, `<= 18` compute SPIR-Vs, Android `65/0`, and all new SPIR-Vs pass `spirv-val --target-env vulkan1.0` with pure `OpCapability Shader`.
- **GPU & Fatal-VVL Regressions (`tests/vulkan_backend`):**
  - Water GI: indoor room sky-leak suppression + red/green wall diffuse/reflection tint under `ProbeWorld/Surfel`; on-screen pillar reflection via Water SSR under `SpecularGiMode::Hybrid`; bit-identity under `Legacy + SpecOff`.
  - Transparent `Blend` PBR GI: red/green bounce bleed on a frosted transparent pane, indoor sky-IBL occlusion on glossy glass, uniform furnace energy conservation (`< 2%`), `Legacy` parity, and `0` Debug Fatal-VVL errors.
- **Full Gates:** Release `shader_system`, `renderer`, `vulkan_backend -L gpu`, `image_regression -L gpu` (`165/165`), `runtime_capi`, Debug Fatal-VVL, Android `arm64-v8a` build, and Bistro 1080p performance check.

## Risks & Open Questions

- **Risk:** `WorldProbe` `6×6` octahedral resolution is low-frequency for mirror-flat indoor glass. **Mitigation:** Explicit `planarReceiver` surfaces continue to take priority for hero mirrors/panes, and Water uses crisp `Water SSR` as its primary reflection before falling back to `WorldProbe`.

## Out of Scope / Future Work

- Multi-layer transparent glass SSR / refraction pass.
- Wave 12B: dynamic rigid-body Surfel attachment / motion-vector reprojection.
