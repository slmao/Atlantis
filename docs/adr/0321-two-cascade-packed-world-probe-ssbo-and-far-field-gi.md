# ADR 0321 — Two-Cascade Packed `WorldProbe` SSBO & Far-Field `64×32×64 m` GI

- **Status:** Accepted
- **Date:** 2026-12-22
- **Spec:** [Spec 0284](../specs/0284-far-field-second-gi-cascade.md)
- **Approval:** Accepted (user, 2026-12-22; joint Spec 0284 + Plan 0284 + ADR 0321 sign-off)
- **Extends:** [ADR 0297](0297-gpu-roma-world-probe-diffuse-gi-and-deferred-composition.md), [ADR 0302](0302-real-scene-local-roma-voxelization-surface-cache-and-compute-relighting.md), [ADR 0307](0307-async-scrolling-multibounce-and-dynamic-roma-gi.md)

## Context

Core Vulkan 1.0 guarantees `maxPerStageDescriptorStorageBuffers >= 4`, and `deferred_opaque_probe/resolve.slang` already binds all 4 Fragment RO SSBOs (`b10..b13`: `probeParamsBuf`, `probeSlots`, `screenParamsBuf`, `screenAnchors`). Extending real-scene GI from `16×8×16 m` (`8 m` radius) to `64×32×64 m` (`32 m` radius) must stay within `<= 4` Fragment RO SSBOs, `0` new shaders, `0` RHI/Vulkan Backend changes, and `kDeferredGiBudget` (`26 MiB`).

## Decision

1. **D1 — Pack Near (Cascade 0) and Far (Cascade 1) into existing `b10` and `b11` SSBOs (`<= 4` Fragment RO SSBOs, `0` new shaders).**
   - `paramsBuffer` (`b10`) stores `[WorldProbeParams_Near, WorldProbeParams_Far]` (`384 B`), gated by `surfaceCacheInfo.w` bit 2 (`0x4u`).
   - Ping-pong `probeBuffers[0..1]` (`b11`) store Cascade 0 slots `[0..nearSlots-1]` followed immediately by Cascade 1 slots `[nearSlots..nearSlots+farSlots-1]`.
   - `light_surfaces.comp.slang` and `world_probe_update.comp.slang` read `slotOffset = params.romaInfo.w` (`0` for Near, `nearSlots` for Far), reusing existing compute pipelines verbatim (`0` new `.spv` files).
   - `resolve.slang` evaluates Cascade 1 only when `worldIrr.a < 0.999 && (flags & 4u) != 0u`, adding `0.000 ms` fragment overhead inside the near core.

2. **D2 — Disjoint dual-cascade `world_probe_update` dispatch & independent Near/Far async scrolling.**
   - Both Near (`[0..2047]`) and Far (`[2048..4095]`) probe updates execute inside the `world_probe_update` RenderGraph pass on strictly disjoint slot ranges (zero WAW hazard, single `ComputeWrite → FragmentRead` barrier).
   - Cascade 1 uses `64³` (`64×32×64 m`, `16×8×16` probes @ `4.0 m` spacing, `65,536` max surface records, `1/8` staggered stride, `β = 0.5`, **`+4.05 MiB` VRAM** → `15.48 MiB < 26 MiB` total).
   - `AsyncDiffuseGiScroller` (`0` extra threads) scrolls Near (`>= 3 m`, `1 m` snap) and Far (`>= 8 m`, `4 m` snap) independently; Near-only scrolls reuse the unchanged Far `shared_ptr` and upload only `[0..nearSlots-1]` via offset `copyBuffer`, preserving zero-pop carry-over on both cascades.

## Consequences

- **Positive:** `4×` linear range (`64×` volume) real-time multi-bounce GI on large scenes at `+4.05 MiB` VRAM, `0` new shaders, `0` new Fragment SSBO bindings, `0` new threads, and `0 B / 0 ms` impact on `Legacy` and small scenes.
- **Trade-offs:** Far cascade `1.0 m` XZ / `0.5 m` Y voxels and `4.0 m` probe spacing are intentionally coarse (architectural/street scale) and do not resolve small fixtures beyond `8 m`.
- **Zero regression:** RHI, Vulkan Backend, RenderGraph, C ABI, Android build, shader ceilings, and `163/163` goldens stay unchanged.

## Alternatives Considered

- **Bind a separate 5th Fragment RO SSBO for Cascade 1:** Rejected — exceeds Vulkan 1.0 core `maxPerStageDescriptorStorageBuffers = 4`.
- **Enlarge single cascade to `64 m` at `128³` (`0.5 m` voxels):** Rejected — coarsens near-field `0–8 m` voxel resolution by `4×`, breaking thin interior walls and wall-sconce contact bounce.
- **Spawn a second background worker thread for Cascade 1:** Rejected — `64³` voxelization takes `< 3 ms` and triggers only every `>= 8 m`; sharing `AsyncDiffuseGiScroller` keeps ADR-0004 threading minimal.
