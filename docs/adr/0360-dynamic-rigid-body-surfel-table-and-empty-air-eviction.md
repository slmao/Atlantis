# ADR 0360: Dynamic Rigid-Body Surfel Table & Empty-Air Eviction

- **Status:** Accepted
- **Date:** 2026-12-27
- **Deciders:** Human reviewer
- **Acceptance:** Accepted by human reviewer (2026-12-27, joint Spec 0326 + Plan 0326 review)
- **Related Spec:** [Spec 0326](../specs/0326-dynamic-rigid-body-surfel-attachment.md)

## Context

Persistent world-space surfels (`ProbeSurfel`, ADR 0326 / ADR 0336) assume static world coordinates between async BOM voxelization updates (`>= 0.25 m` threshold). Moving rigid bodies leave ghost surfels behind and suffer multi-frame respawn flicker; skinned or despawned meshes leave floating surfels alive because frustum-visible surfels refresh `lastVisibleFrame` even when empty air lies in front of the depth buffer. Adding a 4th G-buffer MRT (`objectId` / screen-space velocity) would cost `4–8 MiB` VRAM @ 1080p, alter all 18+ Deferred record shaders, and still fail when moving bodies go off-screen or behind occluders.

## Decision

1. **Zero-G-Buffer-Change Rigid-Body Attachment via `32 KiB` Transform Table (Extends ADR 0326 / ADR 0336):**
   - Pack `bodySlot ∈ [0..255]` (`0` = static) into existing unused `SurfelGpu::geomAndState.y` bits `24..31` (`64 B` layout unchanged) and `asfloat(maxActiveDynamicSlot)` into `SurfelParams::lifecycleAndCoverage.w` (`256 B` unchanged), with `frameAndFlags.w` bit 4 (`16u`) signaling a 1-frame `hasNewlyPromoted` pulse.
   - Allocate one `32 KiB` host-visible `SurfelDynamicBodyGpu` SSBO (`256 × 128 B`: `ΔM = M_curr * inv(M_prev)`, `inv(M_curr)`, local AABB bounds, status flags) only when `ProbeSurfel` is enabled, bound at `b6` (`surfel_maintain`, `7/16`) and `b10` (`surfel_spawn`, `11/16`).
   - Identify non-skinned opaque rigid bodies via optional trailing `DrawItem::dynamicBodyId` (populated by `RuntimeApplication` from `(entity.generation() << 32) | (entity.index() + 1)`), attaching on spawn and adopting pre-existing static surfels on first frame of motion using an OBB containment test with an outer-face inward-normal guard against touching static floors/walls.
   - Reproject attached surfels (`pos`, cofactor `normal`, BOM-checked `safeOrigin`) rigidly in `surfel_maintain` before tile binning, mark them `dirty` for prioritized `surfel_light` adaptation, gate `surfel_spatial_filter` neighbors by matching `bodySlot`, and recycle immediately on 1-frame `Recycled`/inactive flags.
2. **Center-Tile Empty-Air Floating-Surfel Eviction:**
   - Refresh `lastVisibleFrame` in `surfel_maintain` only when `anyDepthTile` is true (or `bodySlot > 0`), and immediately recycle unattached (`bodySlot == 0`) front-facing visible surfels whose center lies strictly in front of their center 16×16 tile's minimum opaque depth (`tileValid == 0` or `zView + halfDepth + max(0.08 * zView, 0.08) < tileZMin`), eliminating skinned/despawned ghost trails in 1 frame without evicting legitimately occluded behind-wall surfels.

## Consequences

### Positive

- `+32 KiB` VRAM (`18.05 MiB < 26 MiB`), `+0` new SPIR-Vs, `0` G-buffer / `resolve.slang` / RHI / Vulkan / RenderGraph / C ABI / C# / Editor / Android changes.
- Continuous per-frame tracking of translating and rotating rigid bodies (including off-screen & behind occluders) with zero ghost trails and `~0.00 ms` static-scene overhead (`maxActiveDynamicSlot == 0`).
- Immediate 1-frame cleanup of floating surfels left behind by skinned/deforming or despawned meshes.

### Negative / Trade-offs

- Capped at `255` simultaneously tracked moving/recently-moved opaque rigid bodies inside the 16 m Near GI volume (excess bodies gracefully fall back to empty-air eviction + respawn).
- Very thin or deeply interleaved non-convex moving bodies share their OBB bounding volume; outer-face inward-normal guard prevents floor/wall theft while keeping attachment cost to 6 ALU instructions per body.

## Alternatives Considered

- **4th G-Buffer `objectId` / `velocity` MRT:** Heavy VRAM (`+4–8 MiB`), invasive across all Deferred G-buffer shaders, and fails off-screen. Rejected.
- **Screen-space depth/velocity-only reprojection without world-space rigid table:** Cannot track rotating/off-screen bodies or adopt surfels across disocclusions. Rejected.
