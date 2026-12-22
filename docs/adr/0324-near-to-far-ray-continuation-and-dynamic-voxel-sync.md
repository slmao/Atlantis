# ADR 0324 — Acyclic Near→Far Probe Ray Continuation & Single-Pass Dynamic Voxel Sync

- **Status:** Accepted
- **Date:** 2026-12-23
- **Spec:** [Spec 0287](../specs/0287-near-to-far-ray-continuation-and-dynamic-gi-sync.md)
- **Approval:** Accepted (user, 2026-12-23; joint Spec 0287 + Plan 0287 + ADR 0324 sign-off)
- **Extends:** [ADR 0307](0307-async-scrolling-multibounce-and-dynamic-roma-gi.md), [ADR 0317](0317-selective-stratified-cosine-angular-supplement-in-screen-probes.md), [ADR 0321](0321-two-cascade-packed-world-probe-ssbo-and-far-field-gi.md)

## Context

After Wave 8 ([ADR 0321](0321-two-cascade-packed-world-probe-ssbo-and-far-field-gi.md)), Far Cascade 1 (`64×32×64 m`) shades pixels beyond the Near `16×8×16 m` border, but Near `WorldProbe` and `ScreenProbe` rays escaping Near still sample unoccluded `skyEnvCube` (causing sky-leak in `> 16 m` halls and missing `8–32 m` bounce). Meanwhile, `StaticVoxelSceneCache` only diffs transforms of initial-load entities in two sequential Near/Far passes (allowing Near mutations to shadow Far dirty checks) and does not ingest runtime spawns, despawns, or material/emissive edits.

## Decision

1. **D1 — Acyclic 1-frame-lagged Near→Far probe ray continuation (`0 B` VRAM, `0` new shaders, `0` extra GPU barriers).**
   - When Cascade 0 (`world_probe_update`, `slotOffset == 0u`) or `screen_probe_update` (both ROMA and Wave 7B cosine BOM-DDA supplement) records `kTraceEscape` and `(surfaceCacheInfo.w & 4u) != 0u`, evaluate `evaluateNearToFarContinuation()` over the 1-frame-lagged Far probes in `prevSlots[nearTotal..]` at the analytical Near AABB exit point `origin + dir * max(tExit - 0.1, 0.0)`, sampling bilinear `6×6` irradiance at `octEncode(+dir)` divided by `π`, weighted by nearest `8×8` Chebyshev visibility and a gentle back-side factor, and blended with `skyRad` by Far confidence `farConf`.
   - Cascade 1 (`slotOffset != 0u`) always escapes directly to `skyEnvCube`, keeping data flow strictly acyclic (`Cascade 1 → Cascade 0 / ScreenProbe`).
   - `screen_probe_update_scene` reads `prevProbeBuffer` at `b14` (`4` textures + `11` SSBOs = `15 <= kMaxComputeBindings (16)`, within existing `kChunkSets * 12U` Vulkan descriptor pool, `minSsbos` `10U → 11U`, zero extra RenderGraph barrier since `prevProbeRes` is already in `ComputeShaderRead`).

2. **D2 — Single-pass zero-allocation Near+Far dynamic entity/material voxel sync.**
   - `syncDynamicVoxelScene()` diffs live active opaque/mask renderables against the immutable `StaticVoxelSceneCache` snapshot in one pass for both Near and Far, detecting spawns/re-activations, despawns/deactivations, transforms, mesh swaps, opaque↔transparent alpha flips, and albedo/emissive/metallic edits while setting independent `nearDirty`/`farDirty` flags before mutation.
   - Steady-state frames allocate `0 B` via reusable caller-owned scratch vectors and a lazily populated per-scene representative texture-color cache (`diffuseGiTexColorCache_`).
   - When `diffuseGiMode_ != Legacy && !pickGeometryRetained_`, `ensureCatalogMeshLoaded()` retains CPU `PickMeshGeometry` in a dedicated `diffuseGiExtraMeshes_` map (isolated from `pickGeometry_` so `raycast` `NoGeometry` semantics remain unchanged) and lazily merges new meshes copy-on-write into `StaticVoxelSceneCache::meshes` only on in-volume spawn.

## Consequences

- **Positive:** Eliminates fake sky-leak in deep `> 16 m` rooms/alleys, injects real `8–32 m` bounce into Near `WorldProbe` and `ScreenProbe`, and keeps GI live across runtime entity lifecycle and material/emissive changes at `+0 B` VRAM, `0` new shaders, `0` new threads, and `0 B` steady-state CPU allocations.
- **Trade-offs:** Escaping Near rays see Far probes with 1-frame latency and `4 m` Far spatial granularity (far cheaper and simpler than tracing Far ROMA/BOM volumes per Near ray); `screen_probe_update_scene` requires `maxPerStageDescriptorStorageBuffers >= 11` (satisfied on all desktop and mobile GPUs already meeting `>= 10`).
- **Zero regression:** `Legacy`, small scenes, RHI, Vulkan Backend, RenderGraph, C ABI, Android build, Fragment RO SSBO count (`<= 4`), and `163/163` goldens stay unchanged.

## Alternatives Considered

- **Trace Far Cascade 1 BOM/ROMA directly on Near `kTraceEscape`:** Rejected — would require binding 5 extra Far SSBOs (`> kMaxComputeBindings = 16`) in `screen_probe_update_scene` and double trace bandwidth.
- **Read `currProbeBuffer` instead of `prevProbeBuffer` in `screen_probe_update`:** Rejected — introduces a hard Compute→Compute barrier serializing `world_probe_update` and `screen_probe_update` for only a 1-frame Frame-0 difference.
- **Store dynamic GI mesh geometry directly inside `pickGeometry_`:** Rejected — breaks `NoGeometry` raycast behavior when `BootstrapConfig::retainPickGeometry == false`.
