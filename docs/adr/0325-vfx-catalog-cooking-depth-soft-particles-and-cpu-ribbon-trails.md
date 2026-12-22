# ADR 0322 — VFX Catalog Cooking (`type=vfx`), Linear-Depth Soft Particles Pass & CPU Camera-Facing Ribbon Trails

- **Status:** Proposed (Pending Human Review)
- **Date:** 2026-12-23
- **Spec:** [Spec 0285](../specs/0285-vfx-v1-f2-asset-pipeline-soft-particles-and-ribbons.md)
- **Plan:** [Plan 0285](../plans/0285-vfx-v1-f2-asset-pipeline-soft-particles-and-ribbons.md)
- **Extends:** ADR-0043, ADR-0098, ADR 0311, ADR 0318, ADR 0321

## Context

Spec 0284 / ADR 0321 established the VFX V1 F0+F1 foundation (`.avfx` v1, deterministic CPU evaluator, 64 B hardware-instanced sprite rendering inside `drawBlends`, `VfxHost`, C ABI v1.16, and managed co-authoring). Moving to F2 production authoring requires:

1. Build-time cooking of committed `*.vfx.json` files into catalog-addressed `.avfx` artifacts loadable by `AssetGuid` without requiring `.NET` inside `atlantis_asset_cooker` or breaking `atlantis.remote/1` (`ADR-0106`).
2. Temporal flipbook frame blending across adjacent atlas cells.
3. Linear view-space depth soft particles that avoid Vulkan read-write / layout hazards under `VK_API_VERSION_1_0` on both Forward and Deferred paths with zero overhead when unused.
4. Continuous Ribbon / Trail emitters that handle stationary points, camera-parallel motion, and teleportation cleanly.

## Decisions

### D1 — Backward-Compatible `.avfx` v2 & Core-Only Native `.vfx.json` Cooker (`CatalogAssetType::Vfx`)
- `.avfx` advances to schema `2` by appending per-emitter F2 fields (`flipbookBlend`, `softFadeMeters`, ribbon config) after v1's fixed emitter fields, while `decodeVfxArtifact()` decodes both schema `1` (filling F2 defaults) and schema `2`.
- `Atlantis::AssetSystem` gains a self-contained, dependency-free `.vfx.json` (`atlantis.vfx/1`) parser (`vfx_source.cpp`), `.avfx.meta.txt` sidecar (`vfx_metadata.cpp`), `cookVfx()`, and `loadVfxProgram()` — preserving `Atlantis::Core`-only boundaries (`ADR-0043`).
- `CatalogAssetType::Vfx` (`type=vfx`) is added to the catalog source, assembled catalog, `atlantis_asset_cooker --kind=vfx`, and `atlantis_add_vfx_asset()`. `AssetHost` safely omits `Vfx` from `AssetConnection` projections so `atlantis.remote/1` and `ADR-0106` remain completely unchanged in F2.

### D2 — 80 B `VfxParticleInstance` for Zero-Branch-Overhead Flipbook Frame Blending
- `VfxParticleInstance` grows from 64 B to 80 B by adding `loc 6 float4 nextUvAndParams` (`nextU0, nextV0, blendFactor, softFadeMeters`), staying well within Vulkan 1.0's 16-attribute floor (7 attributes total).
- When `blendFactor <= 1e-4` (single-frame or `flipbookBlend == false`), the fragment shader skips the second `spriteTexture.Sample()` call completely.

### D3 — Optional Post-Transparent `vfx_soft_particles` RenderGraph Pass (Zero RHI Changes)
- Hard-edge VFX (`softFadeMeters == 0`) continue to render directly inside `drawBlends` (two-pointer transparent interleaving with scene glass meshes, zero extra pass).
- Soft VFX (`softFadeMeters > 0`) render in an optional linear-HDR RenderGraph pass `vfx_soft_particles` inserted after transparent draws (`DeferredBlend` / continuation / Forward `drawPass`) and before `bloom` **only** when `vfxParticles->hasSoftVfx()` is true.
- Following the proven `projected_decals` (ADR 0311) and `water_surfaces` (ADR 0318) architecture, `vfx_soft_particles` declares `depthResource` in `ResourceState::ShaderRead` with `hasDepthAttachment = false`, performs exact fragment occlusion (`if (fragCoord.z >= sceneDepth) discard;`), and fades alpha by `saturate((linearSceneZ - linearParticleZ) / softFadeMeters)` using `camera.projection[2][3] / (ndcZ + camera.projection[2][2])`.
- `src/vulkan_backend/src/resource_state_mapping.cpp` adds the single missing `DepthAttachmentReadOnly -> ShaderRead` barrier mapping (sibling of `DepthAttachmentReadOnly -> ComputeShaderSampledRead`), requiring **zero** RHI public interface changes and guaranteeing Fatal `VVL=0` in both Forward and Deferred modes.
- When `depthTarget.isSampleable()` is false, `VfxHost` degrades soft emitters cleanly into regular hardware depth-tested `drawBlends` and flags `softParticlesDegraded = true`.

### D4 — Fixed-Step Ring-Buffer CPU Ribbon / Trail Emitter
- `VfxEvaluator` owns bounded ring-buffer history points per `VfxRenderMode::Ribbon` emitter (`ribbonMaxPoints <= 256`), sampling on `dist >= ribbonMinSegmentDist` or max interval, breaking strips cleanly on `dist >= ribbonTeleportDist`, computing cumulative arc-length UVs, and decaying tails under `Drain`.
- `VfxHost::buildPreparedViewCpu` tessellates read-only camera-facing triangle strips (`48 B` `VfxRibbonVertex`, indexed `uint32` triangles) with zero-length skip and camera-parallel normal fallback, rendering via `vfx_ribbon.slang` (hard) or `vfx_ribbon_soft.slang` (soft).

## Consequences

- **Positive:** Games can author `*.vfx.json` visually or via AI/CLI, cook them deterministically into the build catalog, and load them by `AssetGuid` via `IGameContext.Vfx.RegisterProgramAsset(...)`; smoke/splashes blend seamlessly into walls and over water without hard creases; moving projectiles gain crisp deterministic trails; `0 B` extra GPU cost when soft particles or ribbons are unused.
- **Trade-offs:** Soft particles composite after scene transparent glass meshes (as a post-blend depth-sampling pass) rather than interleaving mid-pass with glass, avoiding Vulkan depth attachment/sampler feedback hazards without requiring Vulkan 1.2+ or RHI changes. Hard-edge smoke continues exact glass interleaving.
- **Alternatives Considered:**
  - *Dual read-only depth attachment + sampler in `drawBlends`:* Rejected because Forward mode uses `DepthAttachmentReadWrite` in `drawPass` (feedback hazard), `RenderGraph` forbids dual states for one resource in one pass, and `VulkanCommandList::bindDepthTexture` fixes `SHADER_READ_ONLY_OPTIMAL`.
  - *Exposing `Vfx` over `atlantis.remote/1` now:* Deferred to avoid modifying `ADR-0106` wire conformance vectors until remote authoring of `.vfx.json` is scoped.
