# ADR 0373: Dirty-Column Incremental Voxelization, In-Frame RenderGraph Upload, and Per-Entity Emissive Override

- **Status:** Accepted
- **Date:** 2026-12-27
- **Spec:** [Spec 0339](../specs/0339-incremental-dynamic-surface-cache-and-emissive-gi.md)
- **Plan:** [Plan 0339](../plans/0339-incremental-dynamic-surface-cache-and-emissive-gi.md)
- **Related:** [ADR 0369](0369-specular-gi-lds-pair-packed-variance-and-two-pass-atrous.md), [ADR 0372](0372-gi-quality-tiers-profile-capi-v1-28-and-quarter-res-specular.md)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Context

`ProbeWorld` / `ProbeSurfel` / `Hybrid Specular` GI relies on a `128³` Near Surface Cache (`bomWords`, `columnOffsets`, `surfaceStatic`, 16-axis `romaWords`). Previously:
1. Any dynamic entity move (`>= 0.125 m`), spawn/despawn, or material edit triggered a full CPU revoxelization of all static + dynamic triangles in the `16×8×16 m` Near volume.
2. `ProbeWorldGiResources::uploadSceneSurfaceCache()` allocated transient staging buffers, called `device.waitIdle()` **twice**, copied 100% of all buffers, and forced a full 16-axis `roma_rotate` (`0xFFFF`) even when only emissive radiance changed.
3. `renderer::Material` is immutable and C ABI `v1.28` lacked any per-entity emissive mutation hook, blocking dynamic emissive GI (neon signs, toggles, pulsing panels).
4. Shader manifest budgets are at exact capacity (`uniqueVS = 64/64`, `totalGfx = 264/264`, `uniqueCS = 18/18`, Android `65/0`), while `kDeferredGiBudget` (`26 MiB`) retains `7.95 MiB` of headroom above 1080p `High` (`18.05 MiB`).

## Decision

### D1 — CPU Dirty-Column Incremental Near Voxelization (`IncrementalNearVoxelState`)
- Retain a worker-owned `IncrementalNearVoxelState` (~3.4 MiB CPU RAM) inside `AsyncDiffuseGiScroller` holding the active Near `bomWords`, per-column record spans, `surfaceStatic`, and `initialSlots`.
- Split dynamic updates into three paths via `SurfaceCacheUpdateKind`:
  - **`MaterialOnly`** (`!nearGeometryDirty && nearMaterialDirty`, dirty XY columns `<= 50%`): recompute only dirty columns' `SurfaceVoxelStaticGpu` albedo/emissive in place; leave `bomWords`, `columnOffsets`, `initialSlots`, and `romaWords` completely untouched.
  - **`IncrementalGeometry`** (`nearGeometryDirty`, same volume center, dirty XY columns `<= 50%`): clear and SAT-rasterize only dirty XY columns (`+1` voxel margin) against instances overlapping that 2D XY box, splice updated records into `surfaceStatic`, recompute `columnOffsets` prefix sum from `firstDirtyCol`, and re-nudge only probes within `dirtyAabb + 1 spacing`.
  - **`Full`**: initial load, camera scroll, downgrade, or `> 50%` dirty columns falls back to full `recenterVoxelScene()`.

### D2 — Lazy Reusable In-Frame RenderGraph Staging & Dirty-AABB `roma_rotate` (`+0` New Shaders)
- Allocate `nearStagingBuffer` (`<= 4.44 MiB` @ `128³`) **lazily** on the first same-generation Near refresh (capped inside remaining `kDeferredGiBudget = 26 MiB`), guaranteeing **`+0 B` VRAM on static scenes** and eliminating both `device.waitIdle()` stalls on every dynamic or scrolling refresh by recording `cmd.copyBuffer` / `cmd.fillBuffer` as a RenderGraph transfer pass in `Renderer::drawFrame()` before `roma_rotate` and `light_surfaces`.
- Because `VulkanDevice` enforces single-fence frame synchronization (`submissionFence_` waited before command/staging reuse), one persistent staging buffer is race-free with zero extra fences.
- On `IncrementalGeometry`, clear `surfaceLitBuffer` from `dirtyRecordOffset` onward (`fillBuffer`) so shifted record indices never sample a neighbor's stale multi-bounce radiance; on `MaterialOnly`, keep `surfaceLitBuffer` intact and set `dirtyAxisMask = 0U` (`0` `roma_rotate` dispatches).
- Extend `RomaRotatePush` from `32 B` to `64 B` (`dirtyMinAndPad`, `dirtyMaxAndPad`, `flags bit 1`) so `roma_rotate.comp.slang` performs branchless 32-voxel segment AABB culling against `[dirtyMin, dirtyMax]`, preserving bit-exact `romaWords` with `+0` new shaders and pure Vulkan 1.0 `OpCapability Shader`.

### D3 — Per-Entity Dynamic Emissive Override via `DrawItem` & C ABI `v1.29`
- Keep `renderer::Material` immutable; carry `emissiveOverride` + `hasEmissiveOverride` on `renderer::DrawItem` (read by PBR push-constant paths in `Renderer`) and store active overrides in `RuntimeApplication::entityEmissiveOverrides_`, forwarded to `syncDynamicDiffuseGi()` so emissive edits trigger `MaterialOnly` patches automatically.
- Expose `atlantis_rt_{set,get}_entity_emissive` in C ABI `v1.29` (`ATLANTIS_CAPI_VERSION_MINOR = 29u`) and `IWorldHandle.SetEntityEmissive(EntityGuid, Vec3?)` in `Atlantis.Engine` (selectively gated on ABI `>= 1.29`).

## Consequences

- **Positive:** Eliminates GPU pipeline stalls (`0` `device.waitIdle()`), cuts CPU dynamic revoxelization work by ~10–30× on local moves, skips `roma_rotate` completely on emissive edits and culls 80–95% of BOM reads on local door/occluder motion, unlocks runtime dynamic emissive GI, and adds `+0` shaders and `+0 B` static VRAM.
- **Negative / Trade-offs:** First dynamic/scroll refresh allocates `<= 4.44 MiB` host-visible staging inside `kDeferredGiBudget` (`26 MiB`); `IncrementalGeometry` clears `surfaceLit` for records `>= dirtyRecordOffset` (which `light_surfaces` immediately repopulates in the same frame, losing at most 1 bounce frame on shifted columns).

## Alternatives Considered

1. **GPU Analytic OBB Overlay into `bomWords`/ROMA:** Fails for concave meshes, arbitrary spawned geometry, and dynamic emissive surfaces; requires `+1` compute shader exceeding the `18/18` manifest cap and leaves `waitIdle()` upload stalls unsolved.
2. **Full GPU Triangle Voxelizer Compute Pipeline:** Requires `Storage` usage on mesh vertex/index buffers, `+2–3` new compute shaders breaking the `18/18` cap, and Vulkan 1.0 atomic compaction complexity disproportionate to local dynamic edits.
3. **Eager Staging Allocation in `ProbeWorldGiResources::prepare()`:** Would increase static `Low`-tier VRAM from `10.31 MiB` to `14.75 MiB` (+43%) even when nothing moves. Lazy allocation preserves exact Wave 14C static budgets while remaining bounded inside `kDeferredGiBudget`.
