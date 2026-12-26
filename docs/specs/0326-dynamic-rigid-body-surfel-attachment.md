# Spec: Dynamic Rigid-Body Surfel Attachment & Empty-Air Eviction (Wave 12B)

- **Status:** Approved
- **Author:** AI Agent
- **Created:** 2026-12-27
- **Related Plan(s):** [Plan 0326](../plans/0326-dynamic-rigid-body-surfel-attachment.md)
- **Approval:** Approved by human reviewer (2026-12-27, joint Spec 0326 + Plan 0326 + ADR 0360 review)
- **Related ADR(s):** [ADR 0360](../adr/0360-dynamic-rigid-body-surfel-table-and-empty-air-eviction.md)

## Summary

Extends Atlantis's persistent world-space Surfel Diffuse GI (`DiffuseGiMode::ProbeSurfel`, Spec 0290 / Spec 0301) with **per-frame dynamic rigid-body attachment** (rigid transform & normal reprojection of attached surfels with zero ghost trails and zero coverage pop-in) and **empty-air floating-surfel eviction** (1–2 frame cleanup for skinned/deforming or despawned surfaces), at `+32 KiB` VRAM (`18.05 MiB < 26 MiB`), `+0` new shaders, `0` G-buffer / `DeferredResolve` / RHI / Vulkan / RenderGraph / C ABI / C# / Editor / Android changes, and `~0.00 ms` overhead on static scenes.

## Motivation / Problem Statement

Today, `ProbeSurfel` surfels live at fixed world-space coordinates until either async BOM revoxelization (`>= 0.25 m` movement threshold + worker latency) detects floating surfels or 60 off-screen frames elapse. When an opaque rigid body (moving crate, sliding door, elevator, vehicle, or rigid-animated prop) moves or rotates:
1. Previously spawned surfels stay frozen behind the body as **ghost surfels**, while the body's new surface position drops to `0` coverage and must slowly re-spawn across the 4-frame `2×2` tile stagger, causing **trailing ghosts and patchy pop-in**.
2. Surfels on **skinned or despawned meshes** left floating in empty air still pass the frustum `visible` check and keep resetting `lastVisibleFrame = frameIdx`, remaining alive even though every pixel in their center tile now shows distant background behind them.

## Goals

- Track up to `255` active moving/recently-moved opaque non-skinned rigid bodies inside the Near GI volume via a compact `32 KiB` host-visible transform table (`SurfelDynamicBodyGpu`, `128 B` × `256` slots).
- Attach newly spawned surfels (`surfel_spawn`) and adopt pre-existing static surfels on a body's first frame of motion (`surfel_maintain`) into existing unused `SurfelGpu::geomAndState.y` bits `24..31` (`+0 B` per surfel), rejecting adjacent static floor/wall surfels via an outer-face inward-normal guard.
- Reproject attached surfels rigidly every frame (`pos = ΔM * pos`, `normal = cofactor(ΔA) * normal`, updated BOM-checked `safeOrigin`, prioritized relighting in `surfel_light`, same-body spatial filtering in `surfel_spatial_filter`) and recycle immediately on body despawn, teleport, or slot reassignment.
- Evict unattached (`bodySlot == 0`) floating surfels strictly in front of their center tile's opaque `tileZMin` (or sky) within 1–2 frames without affecting legitimately occluded behind-wall surfels (`zView > tileZMax`).
- Preserve `+0` new SPIR-Vs, `0` G-buffer/RHI/C ABI/Android changes, `~0.00 ms` static-scene cost (`dynamicBodyCount == 0`), and `100%` bit-identical `Legacy`, `ProbeWorld`, `ProbeHybrid`, Forward, and `165/165` image golden outputs.

## Non-Goals

- Per-bone skinned-mesh surfel skinning (skinned meshes keep `dynamicBodyId == 0` and rely on empty-air eviction + fresh respawn).
- Dynamic rigid-body motion-vector G-buffer target (`R16G16F` / `objectId` MRT) or `SpecularGi` motion vectors (deferred to a future motion-vector spec if needed).
- Changes to `shaders/deferred_opaque_probe/write.slang`, `resolve.slang`, RHI, Vulkan Backend, RenderGraph, C ABI, C# SDK, Editor, or Android shader group (`65/0`).

## Requirements

### Functional

- **R1 (Dynamic Rigid-Body Identity & CPU Tracker):**
  - `DrawItem` (`draw_item.h`) adds optional trailing `std::uint64_t dynamicBodyId = 0;` (`0` = static/untracked). `RuntimeApplication` populates it from `(entity.generation() << 32) | (entity.index() + 1)` for non-skinned opaque `Renderable`s (`0` for skinned meshes).
  - `ProbeWorldGiResources` owns a CPU `SurfelDynamicBodyTracker` and a `32 KiB` host-visible SSBO (`256 × 128 B` `SurfelDynamicBodyGpu`: `delta0..2` = `M_curr * inv(M_prev)`, `worldToLocal0..2` = `inv(M_curr)`, `localBoundsMin` + `flags`, `localBoundsMax` + `moveMag`).
  - A body is promoted into a persistent slot `1..255` on first detected transform delta (`|M_curr - M_prev| > 1e-4`), emits a 1-frame `kBodyFlagNewlyPromoted` pulse, stays resident for up to `120` idle frames after stopping, and emits a 1-frame `kBodyFlagRecycled` pulse on despawn, teleport (`> 4.0 m` single-frame jump), or slot eviction.
  - Slot `0` is permanently zeroed (static sentinel). When `activeMaxSlot == 0` (static scene), zero dynamic GPU loops execute.
- **R2 (GPU Attachment, Adoption & Rigid Reprojection):**
  - `SurfelGpu::geomAndState.y` bits `24..31` store `bodySlot ∈ [0..255]` (`0` = static); `surfel_light` preserves bits `16..31` (`0xFFFF0000u`) across relights.
  - `surfel_spawn` (`b10 dynamicBodies`, `11/16` bindings) tests only the winning newly spawned surfel in `tid == 0u` against active body OBBs (tightest containing volume, rejecting touching floor/wall surfels via the outer-face inward-normal guard).
  - `surfel_maintain` (`b6 dynamicBodies`, `7/16` bindings):
    - On `kBodyFlagNewlyPromoted` (`sp.frameAndFlags.w & 16u`), adopts existing `bodySlot == 0` surfels inside the newly promoted body's previous OBB (`worldToLocal * (ΔM * pos)` + outer-face normal guard).
    - For `bodySlot > 0`: recycles immediately if `!Active || Recycled`; if `Moved`, rigidly transforms `posAndRadius.xyz`, `octNormal16`, and refreshes `safeOrigin` against `bomWords`, marks `kSurfelFlagDirty` for urgent relighting, and skips static BOM `floating` eviction (preventing false deletion during async BOM latency).
  - `surfel_spatial_filter` restricts bilateral neighbor sharing to matching `bodySlot` (`selfBody == nbBody`) so moving bodies never bleed filter radiance across stationary background walls.
- **R3 (Empty-Air Floating-Surfel Eviction):**
  - In `surfel_maintain`, `lastVisibleFrame` refreshes only when `anyDepthTile` is true (or `bodySlot > 0`).
  - Any unattached (`bodySlot == 0`) front-facing visible surfel whose center lies strictly in front of all opaque geometry in its center 16×16 tile (`tileValid == 0` sky OR `zView + halfDepth + max(0.08 * zView, 0.08) < tileZMin`) is recycled immediately, clearing ghost surfels from skinned/deforming or despawned geometry in 1 frame without evicting occluded behind-wall surfels (`zView > tileZMax`).

### Non-functional

- **Memory:** `+32 KiB` (`32,768 B`) host-visible SSBO only when `ProbeSurfel` is enabled (`18.02 → 18.05 MiB < 26 MiB` ceiling; `0 B` in `Legacy` / `ProbeWorld` / `ProbeHybrid` / Forward).
- **Performance:** Bistro 1080p static scene (`dynamicBodyCount == 0`): `<= +0.02 ms` delta on `surfel_maintain` + `surfel_spawn`; active moving bodies (`1..16`): `<= +0.05 ms` total.
- **Portability:** Pure Vulkan 1.0 Core SPIR-V (`OpCapability Shader` only); `+0` new vertex/fragment/compute/Android SPIR-Vs (`<= 62` VS, `<= 254` graphics, `<= 18` CS, Android `65/0`).

## Proposed Design

- Extend `SurfelParams::lifecycleAndCoverage.w` (unused `pad` slot, `256 B` unchanged) with `asfloat(maxActiveDynamicSlot)` and `SurfelParams::frameAndFlags.w` bit 4 (`16u`) with `hasNewlyPromotedBodies`.
- Share `computeSurfelSafeOrigin()` in `surfel_common.slang` (or `surfel_maintain` + `surfel_spawn`) and add `SurfelDynamicBodyGpu` (`128 B`) + `transformPoint3x4` / `transformNormal3x3` / `pointInsideBodyObb` helpers in `surfel_common.slang`.
- Run `ProbeWorldGiResources::updateDynamicBodies(drawItems, nearCenter, nearHalfExtents, sceneGeneration)` inside `SceneRenderPipeline::prepareDeferredLive` (only when `surfelEnabled`) and bind `surfelDynamicBodiesBuffer` at `b6` (`surfel_maintain`) and `b10` (`surfel_spawn`) in `renderer.cpp`.

## Architectural Impact

- **Yes — Additive Surfel Dynamic-Body Table & Compute Bindings:** Recorded in [ADR 0360](../adr/0360-dynamic-rigid-body-surfel-table-and-empty-air-eviction.md) (extends ADR 0326, ADR 0336). Zero changes to RHI, Vulkan Backend, RenderGraph, G-buffer formats, `resolve.slang`, C ABI, C# SDK, Editor, or Android runtime.

## Alternatives Considered

1. **4th G-Buffer `objectId` / `velocity` MRT (`R16Uint` / `R16G16F`):** Costs `+4–8 MiB` VRAM @ 1080p, modifies all 18+ Deferred G-buffer record shaders and RHI/RenderGraph MRT setups, and still breaks when a moving object is occluded off-screen. Rejected in favor of exact world-space rigid-body OBB attachment (`32 KiB`, works off-screen and across occlusion).
2. **CPU-side per-surfel tracking:** Impossible without GPU→CPU readback stall. Rejected; compact GPU rigid-body table (`<= 255` bodies, `32 KiB`) runs 100% asynchronously on GPU.

## Testing & Verification Plan

- **Unit tests (`tests/renderer/diffuse_gi_tests.cpp`):** Verify `SurfelDynamicBodyGpu` `128 B` layout, `SurfelDynamicBodyTracker` promotion/delta/inverse/rotation/cooldown/teleport/despawn/eviction/scene-reset invariants, and `ProbeSurfel` 1080p budget (`< 26 MiB`).
- **GPU & Fatal-VVL tests (`tests/vulkan_backend/surfel_gi_gpu_tests.cpp`):**
  1. Translating & rotating rigid box: pre-existing static surfels are adopted on frame 1 of motion (`bodySlot > 0`), translate/rotate cleanly with the box (zero trailing ghost surfels behind the box, adjacent floor surfels stay unattached on the floor), and adapt GI color cleanly when sliding from a red wall toward a green wall.
  2. Despawn / teleport: attached surfels recycle on the exact frame the body disappears or teleports.
  3. Empty-air eviction: unattached (`dynamicBodyId == 0`) moving/vanishing mesh surfels floating in front of distant background recycle cleanly in 1–2 frames, while legitimately occluded surfels behind a foreground occluder survive turn-back intact.
- **Full gates:** Release `shader_system`, `renderer`, `vulkan_backend -L gpu`, `image_regression -L gpu` (`165/165`), `runtime/capi`; Debug Fatal-VVL (`ATLANTIS_VVL_FATAL=1`) `[diffuse_gi]`; Android `arm64-v8a` build; Bistro 1080p `build-prof` non-regression.

## Risks & Open Questions

- **Risk:** A tightly stacked moving box resting on a static floor could accidentally adopt floor surfels if OBB padding is too loose. **Mitigation:** Tight `0.025 m` local padding combined with the outer-face inward-normal guard (`rel` near outer face & `sign(rel) * localN < -0.5` rejected), verified directly by GPU regression test.

## Out of Scope / Future Work

- Per-bone skinned-mesh surfel attachment / full-screen velocity buffer for TAA + Specular GI motion vectors.
