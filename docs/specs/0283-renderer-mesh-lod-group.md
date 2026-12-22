# Spec 0283 — Renderer Native `MeshLodGroup` (Automatic Screen-Coverage LOD, C ABI v1.17, and `ILodView`)

- **Status:** Approved
- **Author:** Antigravity
- **Date:** 2026-12-22
- **Related Plan(s):** [Plan 0283](../plans/0283-renderer-mesh-lod-group.md)
- **Approval:** slmao, 2026-12-22, joint E3 + E2 approval authorizing implementation through verification and PR (renumbered `0282/0319/v1.16 -> 0283/0320/v1.17` on rebase after PR #695)
- **Related ADR(s):** [ADR 0320](../adr/0320-renderer-mesh-lod-group-and-capi-v1-17.md) (Accepted)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).
Keep prose focused on problem, goals, requirements, and architecture. Move file
lists, sequencing, and checklists to the Plan.

## Problem / Motivation

Modern PBR tactical and large-world scenes in Atlantis (such as `Tidefront V0.4 Ebbtide Harbor` with `18,046`-tri LOD0 / `9,843`-tri LOD1 / `6,666`-tri LOD2 GPU-skinned infantry and `54,416`-tri / `35,090`-tri / `31,016`-tri armored vehicles) require automatic level-of-detail switching as the camera zooms between close-up views and high-altitude overviews. Managing LOD in game code forces duplicate entity hierarchies, breaks per-LOD hardware instancing coalescing, prevents coarser shadow-map-only LOD selection, and duplicates skeletal pose evaluation across LOD copies.

Atlantis needs a Renderer-native, zero-shader-change `MeshLodGroup` system that resolves projected screen-height LOD levels **before** draw sorting and shadow-caster sorting so static and GPU-skinned entities automatically coalesce into per-LOD instanced draw calls while adding **zero overhead when unused**.

## Goals

- Provide a backend-agnostic, pure-CPU `MeshLodGroup` selection contract in `Atlantis Renderer` (`kMaxMeshLodLevels = 4`) using FOV-aware, resolution-independent projected screen-height fraction (`worldRadius * |P[5]| / d`), hysteresis deadband, global `lodBias`, `forcedLod`, `shadowLodBias`, `cullScreenHeight`, and optional `boundingRadiusOverride` for atomic multi-submesh switching.
- Resolve LOD levels in `Renderer::drawFrame()` strictly **before** `drawOrderFor()`, `shadowCasterOrderFor()`, and `buildDirectionalCascadeBatches()` so all entities selecting the same LOD automatically batch into contiguous instanced / skinned draws while keeping 1:1 indices with `mainPipelinesByDrawItem` and `cascadeMaskPipelinesByDrawItem`.
- Support GPU-skinned LOD chains with zero duplicate skeleton evaluation by swapping only the coarser LOD's per-vertex `skinBuffer` while retaining the entity's single evaluated `skinJointPaletteOffset` (validating matching `jointCount`).
- Expose Runtime `LodHost` with synchronous on-demand catalog mesh loading, dynamic-eviction pinning, per-entity hysteresis slots, and live/capture parity (`RuntimeApplication` + `frame_capture.cpp`).
- Expose additive C ABI v1.17 (`atlantis_rt_lod_register_mesh_group`, `atlantis_rt_lod_unregister_mesh_group`, `atlantis_rt_lod_set_global_bias`, `atlantis_rt_lod_get_stats`) and non-breaking managed `IGameContext.Lod` (`ILodView`) with zero steady-state managed allocation (`GC = (0, 0, 0)`).
- Incur **zero passes, zero extra copies, zero VRAM, and bit-identical output** on scenes that register no `MeshLodGroup`.

## Non-Goals

- Cross-fade / dithered stipple LOD blending (discrete switching with hysteresis is v1 scope).
- Per-LOD material swaps or billboard impostor baking (all LOD levels in a group share the entity's `Material`).
- `.ascene` scene-grammar LOD component blocks or Editor/MCP LOD authoring UI (deferred to a follow-up authoring spec).
- Any shader, RHI, Vulkan backend, or asset-format (`.amesh`/`.askin`/`.aanim`) modifications.

## Requirements

- **R1 — Pure Renderer `MeshLodGroup` & Screen-Coverage Math (`src/renderer/`):**
  - Define `kMaxMeshLodLevels = 4`, `MeshLodLevel { const Mesh* mesh; const rhi::Buffer* skinBuffer; float minScreenHeight; }`, `MeshLodGroup { levels[4], levelCount, hysteresis, shadowLodBias, cullScreenHeight, boundingRadiusOverride }`, `LodCameraParams { cameraWorldPosition[3], projectionYScale, lodBias, forcedLod }`, and `LodSelectionResult { const Mesh* mesh; const rhi::Buffer* skinBuffer; uint8_t lodIndex; bool culled; }`.
  - `computeProjectedScreenHeight(localBounds, objectToWorld, cameraWorldPosition, projectionYScale, boundingRadiusOverride)`:
    - Computes world bounding sphere center from `objectToWorld * localBoundsCenter` (or translation when bounds are absent) and world radius as `maxColScale * (boundingRadiusOverride > 0 ? boundingRadiusOverride : halfDiagonal(localBounds))`.
    - Distance `d = max(distance(worldCenter, cameraWorldPosition), 1e-4f)`; returns `clamp((worldRadius * |projectionYScale|) / d, 0.0f, 1000.0f)` (`projectionYScale = |projection[5]|`).
    - When `cameraWorldPosition` is inside the bounding sphere (`d <= worldRadius`), returns `>= 1.0f` so LOD0 is always selected.
  - `selectMeshLod(group, localBounds, objectToWorld, camera, hysteresisSlot, isShadow)`:
    - Computes `effectiveHeight = screenHeight * pow(2.0f, -lodBias)` (where positive `lodBias` shifts toward coarser LODs and negative toward finer LODs).
    - If `cullScreenHeight > 0` and `effectiveHeight < cullScreenHeight` (and `forcedLod < 0`), returns `culled = true`.
    - If `forcedLod >= 0`, selects `min(forcedLod, levelCount - 1)` directly without culling.
    - Otherwise selects the finest `i` where `effectiveHeight >= levels[i].minScreenHeight` (with `levels[0].minScreenHeight >= levels[1] >= ... >= 0`), applying `±hysteresis` deadband relative to `*hysteresisSlot` on non-shadow queries when `*hysteresisSlot < levelCount`, updating `*hysteresisSlot` to the chosen primary index.
    - On shadow queries (`isShadow == true`), never mutates `hysteresisSlot` and applies `min(selected + shadowLodBias, levelCount - 1)`.
- **R2 — `DrawItem`, `FrameRenderParams`, `FrameDrawStats` & `Renderer::drawFrame()`:**
  - Append trailing optional fields `const MeshLodGroup* lodGroup = nullptr` and `std::uint8_t* lodHysteresisSlot = nullptr` to `DrawItem`.
  - Append trailing optional `std::optional<LodCameraParams> lodCamera = std::nullopt` to `FrameRenderParams` and `std::array<std::uint32_t, kMaxMeshLodLevels> primaryLodCounts{}` + `std::uint32_t primaryLodCulled = 0` to `FrameDrawStats`.
  - Fast path: when `!params.lodCamera.has_value()` or no item has `lodGroup != nullptr`, `Renderer::drawFrame()` allocates zero scratch vectors and follows the existing code path identically.
  - Active path: resolves primary draw items and shadow-caster draw items **before** sorting while keeping 1:1 array indices with parallel pipeline spans (`instancing`, `skinning`, `ambientOcclusion`, `diffuseGi`, `directionalCascades`). Skinned LOD swaps defensively require a non-null `res.skinBuffer` (falling back to LOD0 if missing so vertex and skin buffer counts never mismatch).
  - Forward `lodCamera` through `SceneRenderPipeline::recordLiveView` (`LiveViewRecordBindings::lodCamera`).
- **R3 — Runtime `LodHost`, `AnimationHost` Skin Seam & Capture Parity (`src/runtime/`):**
  - Extend `AnimationHost` with `ensureMeshSkinLoaded(assetCatalogPath, meshAsset, mesh, device)`, `skinBufferForMesh(meshAsset)`, and `jointCountForMesh(meshAsset)` so registered coarser skinned LOD meshes load their companion `.askin` GPU weight buffers and validate identical `jointCount` against the base LOD0 skin.
  - Add `atlantis::runtime::LodHost` storing registered base-mesh `AssetId -> MeshLodGroup` chains, pinned LOD mesh `AssetId`s, per-entity 1-byte hysteresis slots, global `lodBias`/`forcedLod`, and last-frame `LodStats`.
  - `RuntimeApplication::registerMeshLodGroup(...)` atomically validates `levelCount in [1..4]`, strictly descending finite `minScreenHeight` thresholds, non-negative finite `hysteresis` / `cullScreenHeight` / `boundingRadiusOverride`, loads any non-resident LOD meshes via `ensureCatalogMeshLoaded`, pins them against `releaseAsyncPinsAndEvictUnused` eviction (`lodMeshPins_`), verifies skinned `jointCount` equality when LOD0 is skinned, and registers the resolved `MeshLodGroup`.
  - Wire identical `lodGroup` / `lodHysteresisSlot` / `lodCamera` attachment into both `RuntimeApplication::runFrame()` and `frame_capture.cpp`, and clear scene-scoped hysteresis state on scene swap.
- **R4 — Additive C ABI v1.17 (`atlantis_runtime_capi`):**
  - Bump `ATLANTIS_CAPI_VERSION_MINOR` from `16u` to `17u` (`1.17.0`), keeping all v1.0–v1.16 symbols ABI-frozen.
  - Add `AtlantisMeshLodGroupDesc` (`struct_size`-versioned, `base_mesh_guid`, up to 4 `level_mesh_guids[4]`, `min_screen_heights[4]`, `level_count`, `shadow_lod_bias`, `hysteresis`, `cull_screen_height`, `bounding_radius_override`), `AtlantisLodStats` (`struct_size`-versioned, `registered_groups`, `primary_lod_counts[4]`, `primary_lod_culled`, `global_lod_bias`, `forced_lod`), and 4 exports:
    - `atlantis_rt_lod_register_mesh_group(rt, desc)`
    - `atlantis_rt_lod_unregister_mesh_group(rt, base_mesh_guid)`
    - `atlantis_rt_lod_set_global_bias(rt, lod_bias, forced_lod)`
    - `atlantis_rt_lod_get_stats(rt, out_stats)`
- **R5 — Managed `Atlantis.Engine` `ILodView` (`src/csharp/Atlantis.Engine/`):**
  - Add `LodTypes.cs` (`MeshLodLevelDesc`, `MeshLodGroupDesc`, `LodStats`, `ILodView`, `EmptyLodView`, `HeadlessLodView`), non-breaking default `ILodView Lod => EmptyLodView.Instance;` on `IGameContext`, quarantined `NativeMeshLodGroupDesc` / `NativeLodStats` in `Native/NativeTypes.cs`, P/Invoke bindings in `NativeMethods.cs` / `NativeRuntimeBridge.cs`, and `LiveLodView` in `GameHost.cs`.
  - Zero steady-state managed allocation (`GC = (0, 0, 0)`) on per-frame `GetStats()` and `SetGlobalBias()`.

## Proposed Design & Architectural Impact

- **Renderer Boundary Preserved:** `mesh_lod.h/.cpp` depends strictly on `Atlantis Core`, `Atlantis RHI`, and `Mesh` — zero `AssetSystem`, `World`, `Platform`, or `Vulkan` dependencies.
- **Zero Shader / RHI Changes:** Pre-sort resolution plugs directly into existing `MeshSkinKey{item.mesh, item.skinBuffer}` draw sorting, static instancing ([ADR 0288](../adr/0288-per-instance-vertex-stream-and-static-mesh-instancing.md)), and GPU skinning ([ADR 0291](../adr/0291-gpu-vertex-skinning-ssbo-palette-and-crowd-pose-caching.md)).
- **Recorded Decision:** [ADR 0320](../adr/0320-renderer-mesh-lod-group-and-capi-v1-17.md).
- **Platform Scope:** Core C++20 / C11 / .NET 10 across Windows and Android (Phase 1 compliant; zero Linux code/CI).
