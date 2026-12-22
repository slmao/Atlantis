# ADR 0320: Renderer Native `MeshLodGroup` and Additive C ABI v1.17

- **Status:** Accepted
- **Date:** 2026-12-22
- **Deciders:** slmao
- **Acceptance:** slmao, 2026-12-22, accepted with joint approval of E3 + E2 (renumbered `0319/v1.16 -> 0320/v1.17` on rebase after PR #695)
- **Related Spec:** [Spec 0283](../specs/0283-renderer-mesh-lod-group.md)

Record one decision and its rationale. Follow the
[ADR lifecycle](README.md); keep approval discussion and execution evidence in
PRs. After acceptance, a changed decision requires a new superseding ADR.

## Context

Modern PBR scenes in Atlantis (such as `Tidefront V0.4 Ebbtide Harbor` with `18,046`-tri LOD0 / `9,843`-tri LOD1 / `6,666`-tri LOD2 rigged soldiers and `54,416`-tri / `35,090`-tri / `31,016`-tri armored vehicles) require automatic level-of-detail switching as the RTS camera smoothly zooms between `14 m` close-ups and `220 m` tactical overviews. Managing LOD in game code forces duplicate entity hierarchies, breaks automatic per-LOD GPU instancing batching, cannot apply coarser LODs selectively to directional shadow maps, and forces redundant skeletal animation evaluation across LOD copies.

Atlantis Renderer already owns conservative `Mesh::localBounds()` testing ([ADR 0239](0239-renderer-frustum-culling-deterministic-draw-sorting-and-bind-elision.md)), contiguous `(pipeline, material, mesh, skinBuffer)` hardware instancing ([ADR 0288](0288-per-instance-vertex-stream-and-static-mesh-instancing.md), [ADR 0291](0291-gpu-vertex-skinning-ssbo-palette-and-crowd-pose-caching.md)), and must remain strictly `Core + RHI + RenderGraph` with zero `AssetSystem` or `World` dependencies ([ADR-0022](0022-minimal-renderer-public-api-and-resource-ownership.md)).

## Decision

1. **Pre-Sort Native `MeshLodGroup` Resolution in `Atlantis Renderer`:**
   - Introduce `MeshLodGroup` (`kMaxMeshLodLevels = 4`) and pure screen-coverage math (`computeProjectedScreenHeight`, `selectMeshLod`) in `src/renderer/include/atlantis/renderer/mesh_lod.h`.
   - Metric: FOV-aware, resolution-independent projected vertical screen-height fraction `r_world * |P[5]| / d` using `Mesh::localBounds()` or optional `boundingRadiusOverride` (for synchronous switching across multi-submesh glTF characters and vehicles), with a per-group hysteresis deadband, `shadowLodBias`, and `cullScreenHeight`.
   - `DrawItem` gains optional trailing `const MeshLodGroup* lodGroup = nullptr` and `std::uint8_t* lodHysteresisSlot = nullptr`; `FrameRenderParams` gains optional `std::optional<LodCameraParams> lodCamera = std::nullopt`.
   - `Renderer::drawFrame()` resolves active `MeshLodGroup` items **before** `drawOrderFor()` and `shadowCasterOrderFor()` (skipping allocation/copying entirely when unused). Because resolution happens before sorting, all entities selecting the same LOD automatically coalesce into contiguous instanced/skinned draw calls with **zero shader or RHI changes**.
2. **Skinned LOD Reuse of Single Evaluated Joint Palette:**
   - Each `MeshLodLevel` pairs `(const Mesh* mesh, const rhi::Buffer* skinBuffer)`. Coarser LOD levels of a skinned mesh swap only the per-vertex skin-weights buffer (`binding 2`) while keeping the entity's existing `skinJointPaletteOffset` (`binding 9`) intact.
   - `AnimationHost` validates identical `jointCount` on LOD group registration and exposes `skinBufferForMesh(AssetId)` / `jointCountForMesh(AssetId)` / `ensureMeshSkinLoaded(...)`, ensuring zero duplicate skeleton evaluation and zero animation pop across LOD transitions.
3. **Runtime-Owned `LodHost` with On-Demand Catalog Loading & Eviction Pinning:**
   - `atlantis::runtime::LodHost` maps base LOD0 `AssetId` → `MeshLodGroup`, maintains per-entity 1-byte hysteresis slots, tracks live per-LOD `FrameDrawStats::primaryLodCounts[4]` / `primaryLodCulled`, and pins catalog-loaded LOD1/LOD2/LOD3 meshes against dynamic async eviction.
   - Both `RuntimeApplication::runFrame()` and `frame_capture.cpp` attach `LodHost` groups identically for live/capture parity.
4. **Additive C ABI v1.17 & Non-Breaking Managed `IGameContext.Lod`:**
   - `ATLANTIS_CAPI_VERSION_MINOR` advances `16 → 17` (following [ADR 0319](0319-masked-overlay-slot-sockets-and-capi-v1-16.md)) with 4 additive exports (`atlantis_rt_lod_register_mesh_group`, `atlantis_rt_lod_unregister_mesh_group`, `atlantis_rt_lod_set_global_bias`, `atlantis_rt_lod_get_stats`).
   - `Atlantis.Engine` exposes `ILodView` via default property `IGameContext.Lod => EmptyLodView.Instance` with zero steady-state managed allocation (`LiveLodView`) and headless recording (`HeadlessLodView`).

## Consequences

### Positive

- Static and GPU-skinned entities automatically adapt triangle detail to camera zoom and FOV, coalescing into per-LOD hardware-instanced batches with zero shader permutations.
- Directional shadow maps automatically render coarser LODs via `shadowLodBias`, cutting shadow vertex load without visual degradation.
- Multi-submesh glTF characters and vehicles switch LOD atomically on the same frame via `boundingRadiusOverride`.
- Zero CPU/GPU/VRAM cost on scenes without registered `MeshLodGroup`s.

### Negative / Trade-offs

- Switching is discrete (guarded by a hysteresis deadband) rather than stipple/dither cross-faded; stipple blending can be added later if desired.
- All LOD levels within a group share the entity's single `Material`; per-LOD material swaps (e.g., billboard impostors) are out of scope for v1.
- Registering LOD1/LOD2/LOD3 meshes synchronously loads their vertex/index/skin buffers into GPU memory up front (bounded by the caller's registered chains).

## Alternatives Considered

1. **Managed C# LOD switching by spawning multiple entities per LOD:** Rejected due to `3×` entity/transform/animation cost, broken shadow-only LOD bias, and duplicated projection math in every game.
2. **Distance-in-meters LOD thresholds:** Rejected because fixed meter distances fail under variable camera FOV (telephoto vs wide RTS zoom) and heterogeneous object sizes.
3. **`.ascene` grammar LOD component before Renderer/Runtime contract:** Deferred to keep this slice decoupled from scene-schema fingerprinting ([Spec 0049](../specs/0049-schema-driven-authoring-scene.md)) and Editor/MCP authoring; future scene-authored LOD blocks can directly register into `LodHost`.
