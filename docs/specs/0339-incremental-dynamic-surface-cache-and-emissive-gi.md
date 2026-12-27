# Spec 0339: Local Dynamic Occlusion & Dynamic Emissive Incremental Surface Cache (Wave 15A)

- **Status:** Approved
- **Author:** AI Agent
- **Date:** 2026-12-27
- **Joint Human Review:** Approved (owner, 2026-12-27; Q1 lazy staging & Q2 C ABI v1.29 confirmed)
- **Related:** [ADR 0373](../adr/0373-dirty-column-incremental-voxelization-inframe-upload-and-emissive-override.md), [Plan 0339](../plans/0339-incremental-dynamic-surface-cache-and-emissive-gi.md), [Spec 0335](0335-specular-gi-svgf-denoiser-and-dynamic-emissive-linkage.md), [Spec 0338](0338-gi-quality-tiers.md)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Problem

Atlantis's `ProbeWorld` / `ProbeSurfel` / `Hybrid Specular` GI stack currently updates the `128³` Near Surface Cache via a full-volume CPU revoxelization (`recenterVoxelScene()`) followed by a synchronous standalone GPU upload (`ProbeWorldGiResources::uploadSceneSurfaceCache()`) that invokes **two full `device.waitIdle()` stalls** and re-rotates all 16 ROMA axes unconditionally (`0xFFFF`). Furthermore, `renderer::Material` is immutable and C ABI `v1.28` has no per-entity emissive override, preventing gameplay from toggling or pulsing emissive surfaces (e.g., neon signs, switches, glowing panels) into real-time GI without pre-authored swap materials or scene reloads.

## Goals

1. **Dirty-Column Incremental Near Voxelization (`R1`):** When dynamic occluders move, spawn/despawn, or change emissive/albedo inside an unchanged Near volume (`<= 50%` dirty XY columns), update only dirty XY columns and local probe slots instead of re-rasterizing all static triangles.
2. **Zero-`waitIdle()` In-Frame GPU Upload & Dirty-AABB `roma_rotate` (`R2`):** Replace same-generation synchronous `device.waitIdle()` Near uploads with an in-frame RenderGraph transfer pass backed by a lazily allocated reusable staging buffer (`+0 B` VRAM on static scenes; fits inside `kDeferredGiBudget = 26 MiB`), skip `roma_rotate` completely on material/emissive-only edits, and AABB-cull `roma_rotate` threads on local geometry edits (`+0` new shaders).
3. **Runtime Per-Entity Dynamic Emissive Override (`R3`):** Allow runtime per-entity linear emissive RGB overrides without mutating `renderer::Material`, wired through `DrawItem`, `RuntimeApplication`, `syncDynamicVoxelScene()`, C ABI `v1.29`, and `Atlantis.Engine`.
4. **Zero Static Regression (`R4`):** Keep `+0` new SPIR-V shaders (desktop `64/264/18`, Android `65/0`), `+0 B` VRAM on static scenes, `0` VVL errors, and zero Bistro `1920×1080` static frame-time regression across all 4 GI tiers.

## Non-Goals

- GPU-driven triangle voxelization compute pipelines or mesh vertex-buffer storage-usage changes.
- Dynamic skinned-mesh per-bone triangle voxelization (skinned meshes continue using Wave 13 `RG16F` motion-vector Surfel eviction).
- Far Cascade (`64³`) dirty-column sub-patching (Far remains full async rebuild on `>= 1.0 m` moves / `>= 8 m` scrolls).
- `atlantis.remote/1` wire protocol, scene/asset schema, or `Atlantis.Editor` UI changes.

## Requirements

### R1 — CPU Dirty-Column Incremental Near Voxelization & Textured Emissive Ingestion

- `DynamicVoxelSyncResult` shall classify Near/Far changes into `nearGeometryDirty`, `nearMaterialDirty`, `farGeometryDirty`, `farMaterialDirty`, and track the clamped world-space dirty union `nearDirtyMin` / `nearDirtyMax` across all changed, spawned, and despawned Near-overlapping instances.
- `SceneSurfaceCacheUpload` shall carry `SurfaceCacheUpdateKind updateKind` (`Full`, `IncrementalGeometry`, `MaterialOnly`), `dirtyWorldMin`, `dirtyWorldMax`, `dirtyRecordOffset`, and `dirtyRecordCount`.
- `AsyncDiffuseGiScroller` shall retain a worker-owned `IncrementalNearVoxelState` keyed by `(sceneGeneration, volumeCenter, config)`:
  - **`MaterialOnly` (`!nearGeometryDirty && nearMaterialDirty`, same volume, dirty XY columns `<= 50%`):** Re-evaluate only dirty XY columns' `SurfaceVoxelStaticGpu` (`albedoAndFlags`, `emissiveRgb9e5`) from overlapping instances without changing `bomWords`, `columnOffsets`, or `initialSlots`; emit exact `[dirtyRecordOffset, dirtyRecordOffset + dirtyRecordCount)`.
  - **`IncrementalGeometry` (`nearGeometryDirty`, same volume, dirty XY columns `<= 50%`):** Clear and SAT-rasterize only dirty XY columns (`+1` voxel margin) against instances whose 2D XY AABB overlaps that rectangle; splice updated column records into `surfaceStatic`, recompute `columnOffsets` prefix sum from `firstDirtyCol`, re-nudge only `WorldProbeSlotGpu` slots within `dirtyAabb + 1 probe spacing`, and emit padded `dirtyWorldMin/Max` + `[dirtyRecordOffset, totalRecords)`.
  - **`Full` fallback:** Initial load, camera scroll (center change), record-cap downgrade (`128³ -> 96³ -> 64³`), or `> 50%` dirty columns falls back to full `recenterVoxelScene()` and refreshes `IncrementalNearVoxelState`.
- Output of `IncrementalGeometry` and `MaterialOnly` shall be **bit-identical** in `bomWords`, `columnOffsets`, and voxel occupancy/emissive packing to a full `recenterVoxelScene()` rebuild for the same scene state.
- `buildSceneSurfaceCacheUpload()` shall modulate `emissiveFactor` by `decodeRepresentativeTextureColor(emissiveTexture)` when a material defines both `emissiveTexture` and non-zero `emissiveFactor`.

### R2 — Zero-`waitIdle()` In-Frame RenderGraph Upload & Dirty-AABB `roma_rotate`

- `ProbeWorldGiResources` shall provide `stageInFrameNearUpload(rhi::Device&, const SceneSurfaceCacheUpload&)` for same-generation Near refreshes (`bomUploaded && uploadedSceneGeneration == upload.sceneGeneration`):
  - Lazily allocate one reusable `nearStagingBuffer` (`rhi::BufferPurpose::Staging`, `HostVisible`, sized to `bomBytes + columnOffsetsBytes + surfaceStaticBytes + probeBufferBytes` — `<= 4.44 MiB` @ `128³`) on the first same-generation Near refresh if it fits inside remaining `kDeferredGiBudget` (`26 MiB`); otherwise fall back cleanly to `uploadSceneSurfaceCache()`.
  - Copy only dirty byte spans into `nearStagingBuffer` and record a `PendingNearUpload` descriptor consumed by `Renderer::drawFrame()` as a RenderGraph transfer pass *before* `roma_rotate` and `light_surfaces`, performing **zero `device.waitIdle()` calls**.
  - On `MaterialOnly`: upload only the `[dirtyRecordOffset, dirtyRecordOffset + dirtyRecordCount)` slice of `surfaceStaticBuffer`, skip `bomBuffer`/`columnOffsetsBuffer`/`probeBuffers`/`surfaceLitBuffer` writes, and set `dirtyAxisMask = 0U` (**zero `roma_rotate` dispatches**).
  - On `IncrementalGeometry`: upload `bomBuffer`, `columnOffsetsBuffer`, dirty suffix `[dirtyRecordOffset..end)` of `surfaceStaticBuffer`, and nudged probe slots; clear `surfaceLitBuffer` from `dirtyRecordOffset` onward (`fillBuffer`) so shifted record indices never read stale neighbor bounce; set `dirtyAxisMask = 0xFFFFU` with `dirtyAabbActive = true`.
  - On same-generation `Full` (Near camera scroll): upload full `bom`, `columnOffsets`, `surfaceStatic`, and `initialSlots`, clear `surfaceLitBuffer`, and run full `roma_rotate` (`dirtyAabbActive = false`) — still with **zero `device.waitIdle()`**.
- Extend `RomaRotatePush` from `32 B` to `64 B` (`dirtyMinAndPad`, `dirtyMaxAndPad`, `flags bit 1 = kRomaRotateFlagDirtyAabb`). When bit 1 is set, `roma_rotate.comp.slang` shall test each 32-voxel thread segment's padded world AABB against `[dirtyMin, dirtyMax]` and early-return without touching `bomWords` or `romaWords` when disjoint, preserving exact bit-identical `romaWords` to full rotation.

### R3 — Per-Entity Runtime Dynamic Emissive Override (Renderer, Runtime, C ABI `v1.29`, `Atlantis.Engine`)

- `renderer::Material` remains immutable. Add `std::array<float, 3> emissiveOverride{0, 0, 0}; bool hasEmissiveOverride = false;` to `renderer::DrawItem`; `Renderer` uses `emissiveOverride` in PBR push constants when set.
- `RuntimeApplication` shall expose `setEntityEmissive(EntityGuid, std::optional<std::array<float, 3>>)` and `entityEmissive(EntityGuid)`, validating finite non-negative RGB (`<= 1000.0f`), clearing automatically on entity destroy or scene reload, and forwarding overrides to both `drawItems` and `syncDynamicDiffuseGi()` (triggering `MaterialOnly` Surface Cache patches and `Continuous` GI adaptation within `<= 6` frames).
- **C ABI `v1.29`** (`ATLANTIS_CAPI_VERSION_MINOR = 29u`):
  - `int32_t atlantis_rt_set_entity_emissive(AtlantisRuntime* rt, const AtlantisGuid* entity_guid, const float* linear_rgb3_or_null);` (`NULL` clears override; `INVALID_ARGUMENT` on NaN/Inf/negative/`> 1000.0f`; `NOT_FOUND` on unknown entity).
  - `int32_t atlantis_rt_get_entity_emissive(const AtlantisRuntime* rt, const AtlantisGuid* entity_guid, uint8_t* out_has_override, float* out_linear_rgb3);`
- **`Atlantis.Engine` C# SDK:** Add `SetEntityEmissive(EntityGuid entity, Vec3? linearRgb)` on `IWorldHandle` (default interface implementation + selective C ABI `>= 1.29` gating in `NativeRuntimeBridge` so v1.28 native DLLs continue working).

### R4 — Budget, Shader, and Verification Constraints

- Shader counts unchanged: `uniqueVS <= 64`, `totalGfx <= 264`, `uniqueCS <= 18`, Android `65/0`; modified `roma_rotate.comp.slang` validates under `spirv-val --target-env vulkan1.0` with strictly `OpCapability Shader`.
- Static Bistro `1920×1080` VRAM (`+0 B`) and `gpu_span p50` (`<= +0.05 ms`) show zero regression across `Off / Low / Medium / High`.
- Dynamic occluder movement (e.g., sliding door/wall blocking light) and dynamic emissive toggle (`Off -> Bright Red/Green -> Off`) reflect accurately in Diffuse & Specular GI within `<= 6` frames with `0` VVL errors and `0` `device.waitIdle()` stalls.

## Architectural Impact

- **ADR required:** [ADR 0373](../adr/0373-dirty-column-incremental-voxelization-inframe-upload-and-emissive-override.md) (CPU dirty-column incremental voxelizer + lazy in-frame RenderGraph staging + dirty-AABB `roma_rotate` + C ABI `v1.29` per-entity emissive override).
- **Module boundaries:** Unchanged (`Renderer` consumes `DrawItem` and `SceneSurfaceCacheUpload`; `Runtime` owns voxelizer/scroller/overrides; `C API` stays thin over `RuntimeApplication`; `Atlantis.Engine` stays P/Invoke-only).
- **Android / Linux:** Linux headless inherits full incremental Surface Cache & C ABI `v1.29`; Android compiles cleanly with `-Werror` and keeps `65/0` shader manifest unchanged.

## Acceptance Criteria

1. Unit tests verify bit-exact parity of `IncrementalGeometry` and `MaterialOnly` against full `recenterVoxelScene()`, dirty AABB clamping, `> 50%` fallback, and `emissiveTexture` modulation.
2. GPU & Debug Fatal-VVL tests verify:
   - Dirty-AABB `roma_rotate` matches full rotation bit-for-bit across all 16 axes.
   - Zero-`waitIdle()` in-frame `IncrementalGeometry` (moving occluder door blocking/unblocking bounce) and `MaterialOnly` (`0` `roma_rotate` dispatches; emissive flip green → red → off) converge in `<= 6` frames with `0` VVL errors.
   - C ABI `v1.29` `atlantis_rt_{set,get}_entity_emissive` validation, live Deferred GI response, PNG capture, and `Atlantis.Engine` C# tests pass.
3. All existing suites (`shader_system`, `renderer`, `vulkan_backend -L gpu`, `image_regression -L gpu`, `runtime_capi`, `project_model`, `Atlantis.Engine.Tests`, Android `arm64-v8a` Clang `-Werror`) and Bistro `1920×1080` static zero-regression benchmark pass.
