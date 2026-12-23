# ADR 0326 — Persistent World-Space Surfel GI & Packed `b12`/`b13` Resolve Bindings

- **Status:** Accepted
- **Date:** 2026-12-24
- **Spec:** [Spec 0290](../specs/0290-persistent-surfel-gi.md)
- **Approval:** Accepted (user, 2026-12-24; joint Spec 0290 + Plan 0290 + ADR 0326 sign-off)
- **Extends:** [ADR 0297](0297-gpu-roma-world-probe-diffuse-gi-and-deferred-composition.md), [ADR 0300](0300-screen-probe-tile-reconstruction-and-probe-hybrid-diffuse-gi.md), [ADR 0315](0315-screen-probe-continuous-reconstruction-and-adaptive-geometric-origin.md), [ADR 0317](0317-selective-stratified-cosine-angular-supplement-in-screen-probes.md), [ADR 0321](0321-two-cascade-packed-world-probe-ssbo-and-far-field-gi.md), [ADR 0324](0324-near-to-far-ray-continuation-and-dynamic-voxel-sync.md)

## Context

`ScreenProbe` (`ProbeHybrid`) binds one screen-aligned anchor per `16×16` tile, which can slide across static geometry under camera motion and cannot represent multiple depth/normal surfaces inside one tile. Introducing a persistent world-space Surfel cache (`DiffuseGiMode::ProbeSurfel`) must respect Atlantis's Vulkan 1.0 Core limits: `kMaxFragmentStorageBuffers = 4` (`b10..b13`), `kMaxComputeBindings = 16` (`<= 12` SSBOs/set), no `dispatchIndirect` in RHI, `kDeferredGiBudget = 26 MiB` (`14.36 MiB` used by Near `128³` + Far `64³` `WorldProbe`), and strict graphics SPIR-V budgets.

## Decision

1. **D1 — Mutually exclusive `DiffuseGiMode::ProbeSurfel` sharing Near/Far `WorldProbe` + `ROMA-2Z` + `SurfaceCache`.**
   - `ProbeSurfel` replaces `ScreenProbe` (never allocates `ScreenProbe` buffers and never adds `ScreenProbe` + `Surfel` estimates). `WorldProbe` dual cascades continue supplying low-frequency fallback (`ww = (1 - ws) * Cw`), acyclic multi-bounce feedback (`β = 0.5`), and Wave 9A Near→Far ray continuation.
   - Persistent `32,768 × 64 B` (`2.00 MiB`) `DeviceLocal` Surfel pool managed by 5 Windows-only pure-Vulkan-1.0 compute shaders (`surfel_maintain`, `surfel_tile_prefix`, `surfel_bin_scatter`, `surfel_spawn`, `surfel_light`) + `surfel_clear` (`cmd.fillBuffer`), using underflow-safe monotonic `allocCursor` free-list pops, exact 2-level prefix-sum 16×16 screen-tile binning, fixed upper-bound `surfel_light` dispatch with early-exit (`0` RHI/Vulkan/RenderGraph changes), and world-seeded `(surfelId, frameIdx)` Wave 7B cosine BOM-DDA with clean distribution-mode sample-count reset.

2. **D2 — Zero-new-graphics-shader fragment reconstruction via `uint`/`uint4` typed SSBO reuse on `b12`/`b13`.**
   - `DeferredResolve` keeps `4/4` Fragment RO SSBOs (`b10` `WorldProbeParams`, `b11` `WorldProbeSlot`, `b12` `StructuredBuffer<uint>`, `b13` `StructuredBuffer<uint4>`) and `+0` graphics SPIR-Vs.
   - `WorldProbeParams::surfaceCacheInfo.w` bit 3 (`0x8u`) selects Surfel mode (`b12` = `DeviceLocal` `surfelTileIndex` header + tile `(offset, count)` table + compacted IDs; `b13` = `DeviceLocal` `surfelPool` `4 × uint4`), keeping `ScreenProbe` (`bit 0`) intact with `0 B` extra fullscreen HDR target (`17.65 MiB < 26 MiB` @ 1080p Near+Far).
   - Per-pixel reconstruction derives `pixelGeoN` from `resolve.slang`'s existing `ddx`/`ddy(worldPosition)` (`0` extra depth taps) and applies $C^1$ zero-boundary `k*k` disk weights, two-sided plane error, smooth normal gating, and unnormalized support `Cs`.

## Consequences

- **Positive:** Persistent world-space history survives camera pan/turn-around, supports multiple surfaces per 16×16 tile, runs completely within existing RHI/Vulkan/RenderGraph/4-SSBO/26-MiB boundaries (`+0` graphics SPIR-Vs, `0` Android impact), and enables fair A/B comparison against Wave 9A `ProbeHybrid`.
- **Trade-offs:** Newly spawned surfels are lit on frame `N` and enter neighboring tile candidate lists on frame `N+1` (avoiding 1-frame tile-border seams; frame `N` smoothly blends from `WorldProbe`); `resolve.slang` evaluates one uniform branch on `b12`/`b13` (verified by `<= +0.03 ms` `ProbeHybrid` non-regression gate).
- **Zero regression:** `Legacy`, `ProbeWorld`, RHI, Vulkan Backend, RenderGraph, C ABI, Android build, and `163/163` goldens stay unchanged.

## Alternatives Considered

- **Full-resolution Compute Surfel reconstruction into an intermediate `Rgba16Float` texture:** Rejected — adds `15.82 MiB` @ 1080p (`33.5 MiB > 26 MiB` budget) plus an extra G-Buffer pass.
- **Add 6 dedicated `deferred/resolve_surfel_*` fragment shader variants or raise `kMaxFragmentStorageBuffers`:** Rejected — violates Vulkan 1.0 Core's minimum 4-SSBO fragment limit and increases graphics SPIR-V count unnecessarily.
- **Add `dispatchIndirect` to RHI/Vulkan Backend for `surfel_light`:** Rejected — unnecessary RHI/Vulkan surface expansion when early-exit empty workgroups over `4,096–8,160` groups cost `< 0.005 ms`.
