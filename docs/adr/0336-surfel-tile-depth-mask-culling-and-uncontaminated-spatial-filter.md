# ADR 0336 — Per-Tile Depth-Mask Culling, Packed Log-Depth Entry Tags & Uncontaminated Surfel Spatial Filter

- **Status:** Accepted
- **Date:** 2026-12-24
- **Spec:** [Spec 0301](../specs/0301-surfel-gi-tile-depth-culling-and-spatial-smoothing.md)
- **Approval:** Accepted (user, 2026-12-24; joint Spec 0301 + Plan 0301 + ADR 0336 sign-off)
- **Extends:** [ADR 0326](0326-persistent-world-space-surfel-gi-and-packed-resolve-bindings.md)

## Context

Wave 10A (`ProbeSurfel`, ADR 0326) demonstrated low compute overhead (`0.496 ms` across 6 passes) and `-10.5%` to `-18.4%` lower `180°` turn-back residual than `ProbeHybrid`, but exposed two production bottlenecks:
1. `DeferredResolve` rose from `0.953 ms` (`ProbeHybrid`) to `1.570 ms` (`ProbeSurfel`) because `surfel_maintain`/`surfel_bin_scatter` binned frustum-visible surfels without depth or backface culling, forcing full-resolution fragments to test occluded and cross-depth surfels.
2. Independent per-surfel EMA without spatial sharing caused visible circular disk blotches on uniform low-light interior surfaces (observed on P5.34 `bistro-unity` `06 >6m Scrolled` ceiling) after teleports.

Both fixes must preserve `kMaxFragmentStorageBuffers = 4` (`b10..b13`), `+0` graphics SPIR-Vs, `kDeferredGiBudget = 26 MiB`, zero RHI/Vulkan/RenderGraph changes, and pure Vulkan 1.0 Core SPIR-V.

## Decision

1. **D1 — Per-Tile `[zMin, zMax] + 32-Bit Depth-Slice Mask` in `surfelTileScratch` + 16-Bit Log-Depth Entry Tags in `b12`.**
   - Add `diffuse_gi/surfel_tile_depth` (`[numthreads(8,8,1)]` per `16×16` tile) writing `[zMin, zMax, depthSliceMask32, valid]` into an expanded tail of `surfelTileScratch` (`+128 KiB` @ 1080p, `0` new bindings in `surfel_maintain` or `surfel_bin_scatter`).
   - Gate tile counting and scattering identically on exact disk-vs-tile-AABB, conservative backface culling (`dot(sN, camPos - pos) >= -0.85 * dist - r`), sub-pixel clutter filtering (`projRadiusPx >= 1.5`), and `[zView - r, zView + r]` overlap against tile `[zMin, zMax]` + `depthSliceMask32` while preserving frustum-based offscreen lifetime retention.
   - Pack `8-bit` quantized log-depth `[zMinQ, zMaxQ]` (`[0.05 m .. 128 m]`) into unused bits `[16..31]` of each `surfelTileIndex` entry (`+0 B` VRAM) so `evaluateSurfelIrradiance()` skips cross-depth silhouette surfels in 2 ALU ops before fetching `surfelPool`.

2. **D2 — `0.25 MiB` `surfelRawIrr` Split & Race-Free Coplanar `surfel_spatial_filter`.**
   - Separate raw temporal EMA irradiance into `DeviceLocal` `surfelRawIrr` (`32,768 × 8 B = 0.25 MiB`, `uint2`) read/written by `surfel_light` (`12` SSBOs `<= 12` limit of ADR 0326) and warm-seeded by `surfel_spawn` from coplanar tile neighbors.
   - Run `diffuse_gi/surfel_spatial_filter` after `surfel_light` and before `DeferredResolve`: gathers coplanar same-normal (`dot > 0.85`), two-sided plane-gated (`< 0.18 * maxR`), matching-`litVersion` neighbors from `surfelTileIndex` + `surfelRawIrr`, applies Gaussian + firefly-clamped bilateral smoothing, and writes ONLY `surfelPool[i].irradianceAndStats.x/.y` (disjoint from geometry/state bytes read by other threads), leaving `b13` single-buffer and raw temporal history uncontaminated.

## Consequences

- **Positive:** Slashes per-tile surfel load and `DeferredResolve` latency without adding Fragment SSBOs or graphics shaders; eliminates dark-interior circular disk blotches at only `+0.375 MiB` (`18.02 MiB < 26 MiB`) and zero temporal smearing.
- **Trade-offs:** Adds 2 small Windows-only compute passes (`surfel_tile_depth` + `surfel_spatial_filter`, `~0.09–0.13 ms` combined) and raises `ProbeSurfel` compute storage-buffer requirement from `11` to `12` (`<= 12` per ADR 0326).
- **Zero regression:** `Legacy`, `ProbeWorld`, `ProbeHybrid`, RHI, Vulkan Backend, RenderGraph, C ABI, Android, and `163/163` goldens stay unchanged.

## Alternatives Considered

- **Full `2.00 MiB` ping-pong `filteredSurfelPool` copy:** Rejected — wastes `1.75 MiB` duplicating immutable geometry/state/origin fields when only 8 bytes (`irradianceAndStats.xy`) change during spatial filtering.
- **Half-resolution compute Surfel gather + bilateral upsample:** Rejected — adds a fullscreen/half-res `Rgba16Float` RenderTarget (`~4 MiB`) and risks blurring crisp silhouette separation around thin railings/foliage that Wave 10A achieved at full resolution.
