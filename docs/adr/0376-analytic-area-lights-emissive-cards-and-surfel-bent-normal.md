# ADR 0376: Analytic Area Lights, Emissive Cards & Zero-Overhead Surfel Bent Normal Packing

- **Status:** Accepted
- **Date:** 2026-12-27
- **Spec:** [Spec 0342](../specs/0342-area-lights-emissive-cards-and-surfel-bent-normal.md)
- **Plan:** [Plan 0342](../plans/0342-area-lights-emissive-cards-and-surfel-bent-normal.md)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Context

Wave 15B adds two GI quality features under tight existing Phase 1 ceilings:
- Shader manifest counts sit at `65/65` VS, `269/269` Gfx, `18/18` CS, and `67` Android shaders; `kMaxFragmentStorageBuffers` is `4` (`b10..b13`, all occupied in `deferred_resolve_gi_*`); `CameraUniform` (`14,704 B`) is duplicated across ~18 Forward/Deferred shaders and audited by Legacy Deferred `--gate` counters.
- `SurfelGpu` is fixed at `64 B` (4 × `uint4` coalesced loads), while `surfel_light.comp.slang` already computes 16 ROMA-2Z + optional 16 cosine BOM-DDA world hit distances (`tWorld`).

## Decisions

### D1 — Zero-VRAM Surfel Bent Normal & Contact Occlusion in `SurfelGpu::irradianceAndStats.w`

- Repack `irradianceAndStats.w` (`uint32_t`, replacing unused `maxRayShare`) as `bentOctX8 | (bentOctY8 << 8) | (bentAo8 << 16) | (safeOriginConf8 << 24)`.
- Accumulate local contact visibility `smoothstep(0.08 * contactR, contactR, hit.tWorld)` (`contactR = clamp(3.5 * radius, 0.35, 1.50)`) and unoccluded bent direction directly inside `surfel_light.comp.slang`'s existing ray loops (`+0` extra rays, `+0 B` VRAM), normalizing `bentAo = visSum / normSum` separately from unit `bentN` so open hemispheres yield exact `1.0` (preserving `< 2%` furnace conservation).
- Blend `(bentN, bentAo)` in `evaluateSurfelIrradiance()` from the already-fetched `irrStats.w` (`+0` extra memory reads) and apply multi-bounce diffuse contact occlusion, normal-map cavity alignment, and specular IBL crevice suppression in `resolve.slang`.

### D2 — `AreaLightGpu[16]` Packed in `ProbeWorldGiResources::paramsBuffer[2..7]` with Horizon-Clipped Arvo + Karis MRP

- Pack up to `16` `64 B` `AreaLightGpu` records into slots `[2..7]` (`6 × 192 B = 1,152 B`) of existing `paramsBuffer` (and `farParamsBuffer`), storing active count in `WorldProbeParams::romaInfo.z` (unused in surface-cache mode).
- Keeps `+0` new shaders, `+0` new descriptor bindings (`fragmentStorageBufferCount` stays `4`), `+0 B` `CameraUniform` growth, and exact `0` Legacy Deferred `--gate` counter changes (`+1.31 KiB` Near / `+2.44 KiB` Near+Far VRAM).
- Evaluate direct diffuse via exact horizon-clipped 4-vertex Stokes vector irradiance (`0.5 * |dot(vecIrr, N)|`, no LUT texture) and glossy specular via Karis 2013 Representative Point Method (MRP) with solid-angle roughness widening.

### D3 — Energy-Consistent Dual GI Modes & C ABI `v1.32`

- Prevent direct/indirect double-counting by separating modes via explicit flags:
  - **Area Light (`AffectDirect | AffectGi`):** Analytical direct shading in `DeferredResolve` + analytical direct diffuse relighting in `light_surfaces.comp.slang` (feeds multi-bounce WorldProbe / Surfel / Specular GI without direct double-counting).
  - **Pure Emissive Card (`AffectGi` only):** Injected as a synthetic emissive quad into `StaticVoxelSceneCache` and updated in-frame via Wave 15A (`Spec 0340`) dirty-column incremental voxelization (`0` `waitIdle()`).
- Expose `atlantis_rt_set_area_lights` in C ABI `v1.32` (`80 B` `AtlantisAreaLight`) and `ILightView.SetAreaLights` / `ClearAreaLights` in `Atlantis.Engine` (default interface methods + selective `_abiMinor >= 32u` gating).

## Consequences

- **Positive:** `+0` shaders, `+0 B` Surfel VRAM, `<= 2.5 KiB` total Area Light VRAM, `+0` extra rays, zero LUT textures, zero `CameraUniform` / Legacy Deferred churn, and seamless reuse of Wave 15A incremental Surface Cache uploads for dynamic Emissive Cards.
- **Trade-offs / Limits:** Analytical direct Area Lights require Deferred GI (`Low`/`Medium`/`High`, not Legacy `GI == Off` or Forward); maximum `16` simultaneous active area lights; unshadowed direct area lights (bounced indirect light still receives full ROMA/BOM occlusion).

## Alternatives Considered

1. **Grow `CameraUniform` (+1,040 B) or add a 5th fragment SSBO on `deferred_resolve_*`:** Rejected — forces edits across ~18 Forward/Deferred `.slang` files, breaks Legacy Deferred `--gate` `uniform_write_bytes`/`descriptor_writes` baselines, and exceeds `kMaxFragmentStorageBuffers = 4`.
2. **LTC 2D LUT textures (two 64×64 RGBA16F textures):** Rejected — adds texture bindings and `64 KiB` VRAM when horizon-clipped Stokes diffuse is analytically exact and Karis MRP suffices cleanly for Phase 1 glossy highlights.
3. **Separate `surfelBentNormalBuffer` (128 KiB):** Rejected — repacking unused `maxRayShare` in `SurfelGpu::irradianceAndStats.w` achieves `+0 B` VRAM and `+0` extra loads in `DeferredResolve`.
