# ADR 0359: Water & Transparent GI via Shared WorldProbe SSBOs & Water SSR

- **Status:** Accepted
- **Date:** 2026-12-27
- **Deciders:** Human reviewer
- **Acceptance:** Accepted by human reviewer (2026-12-27, joint Spec 0320 + Plan 0320 review; renumbered `0320/0354 -> 0325/0359` on rebase onto `0e5e600b` / PRs #737–#740)
- **Related Spec:** [Spec 0325](../specs/0325-water-and-transparent-surface-gi.md)

## Context

Opaque surfaces in Deferred mode receive real-time multi-bounce diffuse GI (`WorldProbe` Near/Far + `ScreenProbe`/`Surfel`, ADR 0297/0321/0326) and hybrid specular GI (ADR 0343), whereas `water_surfaces` (ADR 0318) and transparent `MaterialAlphaMode::Blend` PBR meshes in `DeferredBlend` still rely solely on global sky SH and prefiltered sky IBL. Vulkan 1.0 Core imposes a 4-slot read-only fragment storage buffer limit (`bindings 10..13`, ADR 0294), and `DeferredBlend` binds scene depth as `DepthAttachmentReadOnly` rather than `ShaderRead`.

## Decision

1. **Zero-VRAM Borrowed `WorldProbe` Bindings (Extends ADR 0294 / ADR 0306 / ADR 0318 / ADR 0355):**
   - `water_surface_gi` (`#define ATLANTIS_WATER_GI 1`, `sampledTextureBindingCount = 3`, `fragmentStorageBufferCount = 3`) binds existing `waterRecordsFrag` at `b10`, `probeParamsBuf` (Near `[0]` + Far `[1]`) at `b11`, and `probeSlots` at `b12`, extending `WaterSurfacePushConstants.flags` (`bit 0 = hasEnv`, `bit 1 = WorldProbe`, `bit 2 = Water SSR`, `bit 3 = blackSky`) and reusing Spec 0321's inline `traceWaterSsr()` over already-bound `sceneColor` (`b1`) + `depthImage` (`b2`).
   - Eligible `MaterialAlphaMode::Blend` `PbrDirectLit` meshes in `DeferredBlend` bind lazily cached per-`(Material, localShadow, omitEnvSpecular)` pipelines (`deferred/probe_gi/{,local_shadow/}<stem>`, `fragmentStorageBufferCount = 2`) with `probeParamsBuf` at `b10` and `probeSlots` at `b11`.
2. **Chebyshev Distance-Moment & 6-Face Directional Sky-Visibility Occlusion:** Both Water off-screen reflection fallback and Transparent PBR specular IBL combine the `8×8` octahedral `distanceMoments` with 6-face (`±X, ±Y, ±Z`) 5-bit directional sky visibility packed in existing unused `WorldProbeSlot.state.w` (`+0 B`) along reflection vector `R` to blend smoothly between prefiltered sky IBL (open sky) and local `WorldProbe` directional radiance `E(R) / π` (enclosed/occluded rooms of any size or `blackSky`).
3. **Shader Manifest Budget & Platform Closure (Extends ADR 0238 / ADR 0343 / ADR 0354):** Adds `+21` Windows-deferred fragment-only SPIR-Vs (`1` `deferred/water_surface_gi` + `20` `deferred/probe_gi/{,local_shadow/}<stem>`, raising total graphics SPIR-V cap `233 → 254`), `+0` vertex SPIR-Vs (`<= 62`), `+0` compute SPIR-Vs (`<= 18`), and keeps the Android group strictly unchanged (`65/0`).

## Consequences

### Positive

- `+0 B` extra GPU memory, `0` RHI/Vulkan/RenderGraph/C ABI/C#/Editor changes, `0` new RenderGraph passes, and `0` redundant pipeline barriers (`FragmentStorageRead` shared with `DeferredResolve`).
- Crisp wave-distorted Water SSR on-screen plus indoor sky-leak blocking and local colored bounce on both water and transparent glass/translucent PBR meshes.
- `100%` bit-identical behavior for `Legacy + SpecOff`, Forward path, `planarReceiver`, `Additive`, and all `165` image goldens.

### Negative / Trade-offs

- Adds 21 Windows-deferred fragment SPIR-Vs (`+~2 s` incremental shader build).
- Transparent PBR off-screen reflections use `6×6` octahedral `WorldProbe` frequency rather than per-pixel raytracing; hero mirror panes should continue using `planarReceiver`.

## Alternatives Considered

- **Per-fragment BOM-DDA / Surface-Cache tracing inside water & transparent PBR:** Exceeds the 4-slot fragment RO SSBO cap alongside `waterRecordsFrag` and adds heavy raymarch/VGPR cost on overdrawn transparents.
- **Full-res depth copy for glass SSR in `DeferredBlend`:** Adds VRAM and an extra copy pass without solving multi-layer transparency; deferred to future refraction work.
