# Spec 0287 — Near→Far Ray Continuation & Dynamic GI Entity/Material Hot-Sync (Wave 9A)

- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2026-12-23
- **Approval:** Approved (user, 2026-12-23; Q1/Q2 confirmed as recommended)
- **Related Plan(s):** [Plan 0287](../plans/0287-near-to-far-ray-continuation-and-dynamic-gi-sync.md)
- **Related ADR(s):** [ADR 0324](../adr/0324-near-to-far-ray-continuation-and-dynamic-voxel-sync.md) (extends [ADR 0307](../adr/0307-async-scrolling-multibounce-and-dynamic-roma-gi.md), [ADR 0317](../adr/0317-selective-stratified-cosine-angular-supplement-in-screen-probes.md), [ADR 0321](../adr/0321-two-cascade-packed-world-probe-ssbo-and-far-field-gi.md))

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Wave 9A closes the two largest real-world quality and gameplay gaps left after Wave 8's two-cascade clipmap ([Spec 0284](0284-far-field-second-gi-cascade.md)), at **`0 B` extra VRAM**, **`0` new shaders**, **`0` new threads**, and **`0` RHI/Vulkan Backend/RenderGraph/C ABI changes**:

1. **Near→Far Ray Continuation:** When Near Cascade 0 (`16×8×16 m`) rays in `world_probe_update` or `screen_probe_update` escape the Near box (`kTraceEscape`) while Far Cascade 1 (`64×32×64 m`) is active, continue them by querying the 1-frame-lagged Far `WorldProbe` field (`prevSlots`) at the analytical Near exit point along `+dir` instead of sampling unoccluded `skyEnvCube` — eliminating fake sky-leak in `> 16 m` halls/corridors and bringing real `8–32 m` architectural bounce into Near probes.
2. **Dynamic Entity Spawn/Despawn & Material/Emissive Hot-Sync:** Upgrade `StaticVoxelSceneCache` synchronization from transform-only to a single-pass Near+Far diff that dynamically reflects runtime `spawnEntity`, `destroyEntity`, `setEntityActive`, mesh/material swaps, opaque↔transparent transitions, and albedo/emissive/metallic edits with **zero heap allocations in steady state**.

## Motivation / Problem Statement

- **Sky leak & missing distant bounce inside Near (`0–8 m`):** In Wave 8, Far Cascade 1 only shades fragments *outside* the Near volume (`resolve.slang`), while Near `WorldProbe` and `ScreenProbe` rays that exit the `16×8×16 m` box still fall back directly to `skyEnvCube`. In deep interiors (`> 16 m`) or narrow streets, escaping Near rays leak bright outdoor sky through distant walls and miss warm/colored bounce from `8–32 m` architecture.
- **Stale GI on runtime entity & material mutations:** Currently `syncDynamicDiffuseGi` only tracks transforms of entities present at initial scene load, skips retaining CPU mesh geometry in `ensureCatalogMeshLoaded` when `retainPickGeometry == false`, and runs Near then Far sequentially on the mutated snapshot (causing Near updates to shadow Far dirty detection). Spawning/destroying doors/props, toggling active state, or swapping emissive/albedo materials never updates GI until a full scene reload.

## Goals

- Eliminate fake sky-leak and capture real `8–32 m` far-field bounce for escaping Near `WorldProbe` and `ScreenProbe` rays (both ROMA and Wave 7B cosine BOM-DDA supplement) with strictly acyclic `Cascade 1 → Cascade 0 / ScreenProbe` data flow and exact outdoor energy conservation (`irr / π`).
- Reflect runtime entity spawn/despawn, `setEntityActive`, mesh/material swaps, alpha-mode flips, and albedo/emissive/metallic updates across both Near and Far cascades automatically on the existing `AsyncDiffuseGiScroller` worker (`0` new threads), with deterministic `captureImage()` drain and `0` steady-state heap allocations.
- Preserve `0 B` extra GPU VRAM (`15.48 MiB` @ 1080p `ProbeHybrid`), `0` new shaders, pure `OpCapability Shader` SPIR-V (`spirv-val --target-env vulkan1.0`), `<= 4` Fragment RO SSBOs, and `0 B / 0 ms` impact on `Legacy` and small scenes.

## Non-Goals

- Full ray-marching into Far BOM/ROMA from Near shaders (Far `WorldProbe` continuation is sufficient and avoids doubling trace bandwidth).
- Per-bone skinned-mesh GPU voxelization, third cascade (`> 64 m`), or any RHI/Vulkan Backend/RenderGraph/C ABI/golden changes.

## Requirements

### Functional

- **R1 (Near→Far Ray Continuation in `WorldProbe` & `ScreenProbe`).**
  - Add `evaluateNearToFarContinuation()` in `shaders/diffuse_gi/roma_common.slang`: compute analytical forward exit point `exitPos = origin + dir * max(tExit - 0.1, 0.0)` against the Near AABB `[nearCenter ± nearHalfExtents]`, trilinearly query the 8 bracketing Cascade 1 probes in `prevSlots` (`slotOffset = nearTotalSlots`) using nearest `8×8` Chebyshev visibility (`sampleProbeMomentsNearest`) + gentle back-side preference (`0.5 + 0.5 * saturate(dot(-dir, toProbe) * 0.5 + 0.5)`), sample bilinear `6×6` irradiance at `octEncode(+dir)`, convert to outgoing radiance `farIrr / π`, and return `lerp(skyRad, farRad, farConf)` (gracefully falling back to `skyRad` on Frame 0 or outside Far coverage).
  - In `shaders/diffuse_gi/world_probe_update.comp.slang` (`WORLD_PROBE_SURFACE_CACHE`): on `hit.status == kTraceEscape`, when updating Cascade 0 (`slotOffset == 0u`) and `(params.surfaceCacheInfo.w & 4u) != 0u`, evaluate `evaluateNearToFarContinuation()` via existing `paramsBuf[1]` and `prevSlots` (`0` new bindings). Cascade 1 (`slotOffset != 0u`) continues escaping directly to `skyEnvCube` (strictly acyclic).
  - In `shaders/diffuse_gi/screen_probe_update.comp.slang` (`WORLD_PROBE_SURFACE_CACHE`): add read-only SSBO `[[vk::binding(14, 0)]] StructuredBuffer<WorldProbeSlot> prevWorldSlots;` (total `4` textures + `11` SSBOs = `15 <= kMaxComputeBindings (16)`, fitting existing Vulkan `kChunkSets * 12U` pool with zero RHI/Vulkan changes). On `hit.status == kTraceEscape` in **both** the primary ROMA rays and the Wave 7B bounded cosine BOM-DDA supplement, when `(wp.surfaceCacheInfo.w & 4u) != 0u`, call `evaluateNearToFarContinuation()`.
  - In `src/renderer/src/diffuse_gi.cpp` & `src/renderer/src/renderer.cpp`: add binding `14` (`prevProbeBuffer`) to `screenProbeUpdatePipeline` (`useSurfaceCache` only; update `minSsbos` `10U → 11U`), and declare `builder.reads(scrPass, prevProbeRes, ComputeShaderRead)` (`0` extra barriers — `prevProbeRes` is already read in `ComputeShaderRead`).

- **R2 (Dynamic Entity Spawn/Despawn & Material/Emissive Hot-Sync).**
  - In `src/runtime/src/runtime_application.cpp` (`ensureCatalogMeshLoaded`): when `diffuseGiMode_ != DiffuseGiMode::Legacy` and `pickGeometryRetained_ == false`, build CPU `PickMeshGeometry` into a dedicated `diffuseGiExtraMeshes_` map (never polluting `pickGeometry_`, preserving `NoGeometry` raycast semantics); clear it on scene switch/reload/shutdown. Keep `diffuseGiVoxelCache_` alive even if a scene initially has 0 opaque renderables so first-spawn works.
  - Replace the two sequential `updateDynamicVoxelInstances` calls with a single-pass `syncDynamicVoxelScene()` (`src/runtime/src/diffuse_gi_voxelizer.{h,cpp}`) taking live opaque/mask renderables, Near & optional Far bounds/thresholds, optional `extraMeshes`, and caller-owned reusable scratch buffers:
    - Detects **spawned / re-activated** in-volume entities (lazily copy-on-write cloning `meshes` only when a new `meshAsset` is needed), **despawned / deactivated / became-transparent** in-volume entities (compacting `instances` & rebuilding `entityToIndex`), **transform** moves (`>= 0.25 m` Near / `>= 1.0 m` Far or `>= 0.05` rot/scale), **mesh swaps**, and **material/albedo/emissive/metallic edits** (`max |Δ| >= 0.02` or `pureMetal` flip).
    - Computes independent `nearDirty` / `farDirty` flags against the pre-mutation snapshot (fixing Near updates shadowing Far dirty detection), returns `{nullptr, false, false}` with **`0` heap allocations in steady state**, and dispatches dirty cascades onto `AsyncDiffuseGiScroller` (`0` new threads) with deterministic `captureImage()` drain.
  - Maintain a lazily populated per-scene `diffuseGiTexColorCache_` and reusable sync scratch vectors on `RuntimeApplication` for zero steady-state allocations.

- **R3 (Unit, Fatal-VVL GPU, Bistro Visual & Performance Verification).**
  - Add CPU unit tests (`tests/runtime/diffuse_gi_voxelizer_tests.cpp`) covering dynamic spawn (including new mesh from `extraMeshes`), despawn/deactivation, material/emissive/albedo hot-update, transparent alpha-mode flip, dual Near+Far dirty independence, and zero-mutation steady state (`nextCache == nullptr`).
  - Add Fatal-VVL GPU test (`tests/vulkan_backend/scene_surface_cache_gpu_tests.cpp`, Sub-check M): place an open Near `16×8×16 m` room inside a bright blue `skyEnvCube` surrounded by a Far opaque red/dark enclosure at `10–14 m` (strictly outside Near `8 m`, inside Far `32 m`): prove Near `WorldProbe` (`WorldOnlyGi`) and `ScreenProbe` (`ScreenOnlyGi`) rays escaping Near pick up the Far enclosure (suppressing fake blue sky leak and receiving Far red bounce) with `0` VVL errors and `0` NaN/Inf.
  - Benchmark Bistro 1080p `build-prof` (`Legacy`, `ProbeWorld`, `ProbeHybrid`) and verify Bistro interior/street visual quality.

### Non-functional

- **VRAM & Performance:** `+0 B` VRAM (`ProbeHybrid` stays `15.48 MiB < 26 MiB`); Bistro 1080p `ProbeHybrid` GPU p50 delta `<= +0.10 ms` vs. Wave 8 (`+1.079 ms` baseline); `Legacy` & small scenes `+0 B / +0 ms`; steady-state CPU `syncDynamicDiffuseGi` performs `0` heap allocations.
- **Purity & Compatibility:** Pure `OpCapability Shader` SPIR-V (`spirv-val --target-env vulkan1.0`) across all `13/13` GI SPIR-Vs (`0` new shaders); `0` RHI/Vulkan Backend/RenderGraph/C ABI changes; Windows Release/Debug, Android `arm64-v8a` (`atlantis_runtime_host`), `tests/renderer`, `tests/vulkan_backend -L gpu`, `tests/runtime`, and `tests/image_regression -L gpu` (`163/163`) pass under Fatal VVL.

## Proposed Design

- **Shaders:** Add `evaluateNearToFarContinuation()` in `roma_common.slang` (analytical Near AABB exit + nearest Chebyshev + bilinear `6×6` `octEncode(+dir)` over `prevSlots[nearTotal..]`); invoke on `kTraceEscape` in `world_probe_update.comp.slang` (Cascade 0 only, `0` new bindings) and `screen_probe_update.comp.slang` (both ROMA and cosine BOM-DDA supplement, via `b14` `prevWorldSlots`).
- **Renderer:** Add `b14` (`prevProbeBuffer`) to `screenProbeUpdatePipeline` (`useSurfaceCache` only, `minSsbos = 11U`) in `diffuse_gi.cpp` and bind + `reads(scrPass, prevProbeRes, ComputeShaderRead)` in `renderer.cpp`.
- **Runtime:** Retain CPU `PickMeshGeometry` in `diffuseGiExtraMeshes_` inside `ensureCatalogMeshLoaded()` when GI is active without `retainPickGeometry`; replace two-pass dynamic sync with single-pass `syncDynamicVoxelScene()` (`diffuse_gi_voxelizer.{h,cpp}`) and zero-alloc scratch/texture-color caches on `RuntimeApplication`.

## Architectural Impact

Extends [ADR 0307](../adr/0307-async-scrolling-multibounce-and-dynamic-roma-gi.md), [ADR 0317](../adr/0317-selective-stratified-cosine-angular-supplement-in-screen-probes.md), and [ADR 0321](../adr/0321-two-cascade-packed-world-probe-ssbo-and-far-field-gi.md) with acyclic Near→Far probe continuation (`b14` compute read on `prevProbeBuffer`) and single-pass dynamic entity/material GI sync; recorded in [ADR 0324](../adr/0324-near-to-far-ray-continuation-and-dynamic-voxel-sync.md). Zero RHI, Vulkan Backend, RenderGraph, C ABI, shader-count, Fragment SSBO, or thread-count changes.

## Risks & Open Questions

- **Q1 (Near→Far ray continuation in `ScreenProbe` via `b14`):** Bind 1-frame-lagged `prevProbeBuffer` at `b14` in `screen_probe_update_scene` (`minSsbos` `10U → 11U`, `15 <= kMaxComputeBindings (16)`, `0` extra GPU barriers) so **both** `WorldProbe` and `ScreenProbe` (ROMA + cosine supplement) continue escaping Near rays into Far Cascade 1? **(Recommended: yes)**
- **Q2 (Dynamic GI sync scope):** Cover runtime entity spawn, despawn/`setEntityActive`, transform, mesh swap, opaque↔transparent alpha flip, and albedo/emissive/metallic edits in one zero-alloc steady-state Near+Far pass (retaining dynamic CPU mesh geometry separately from `pickGeometry_` when `!retainPickGeometry`)? **(Recommended: yes)**

## Out of Scope / Future Work

- Skinned-mesh dynamic GPU voxelization, direct Far BOM ray-marching from Near shaders, and 3rd GI cascade (`> 64 m`).
