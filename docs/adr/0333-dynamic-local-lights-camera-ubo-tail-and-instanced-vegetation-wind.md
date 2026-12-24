# ADR 0333 — Dynamic Local Lights, Spot-Cone UBO Tail, and Zero-Variant Instanced Vegetation Wind

- **Status:** Accepted
- **Date:** 2026-12-24
- **Deciders:** Atlantis maintainers
- **Acceptance:** Accepted (user, 2026-12-24; renumbered from ADR 0326 / Spec 0289 / C ABI v1.19 to ADR 0333 / Spec 0298 / C ABI v1.20 on merge with `main` after PRs #706–#709)
- **Related Spec:** [Spec 0298](../specs/0298-dynamic-local-lights-and-vegetation-wind.md)
- **Extends:** [ADR-0088](0088-point-light-capacity-and-uniform-budget.md), [ADR-0091](0091-height-fog-and-camera-uniform-tail.md), [ADR-0122](0122-clustered-point-light-culling.md), [ADR 0238](0238-shader-variant-governance-specialization-constants-and-manifest.md), [ADR 0288](0288-hardware-instanced-static-mesh-rendering.md), [ADR 0318](0318-water-surface-pass-and-capi-v1-15.md), [ADR 0320](0320-renderer-native-mesh-lod-groups-and-capi-v1-17.md)

## Context

Managed games built on `Atlantis.Engine` (C ABI v1.19) can render realistic PBR worlds with hardware instancing, `MeshLodGroup` LODs, live water surfaces, and VFX particles, and Atlantis's shaders already evaluate up to `kMaxPointLights = 64` clustered lights in both Forward PBR and Deferred Resolve. However:

1. Local lights can only come from static `.ascene` entities, cannot express directional spot cones, and sun color/intensity and height fog cannot be modulated dynamically at runtime.
2. Vegetation meshes cannot sway in the wind without breaking hardware instancing or proliferating shader variants.
3. Vulkan 1.0 guarantees `maxUniformBufferRange >= 16,384` B (`CameraUniform` currently uses `13,648` B / `13,664` B with `planarScreenToUv`) and `maxPushConstantsSize >= 128` B (`PbrPushConstants` currently uses `112` B; `instanced_shadow.slang` uses `64–80` B). Any solution must preserve Android + Windows Phase 1 portability, zero-variant discipline (`ADR 0238`), and bit-identical golden renders when unused.

## Decision

1. **Extend `CameraUniform` tail with `LocalLightSpotData` (1,024 B) + `VegetationWindData` (32 B).**
   - Append `SpotConeGpu spotCones[64]` (`float direction[3]; uint32_t packedCones;`, 16 B each) at offset `13,648` and `VegetationWindData` (`32` B) at offset `14,672`, yielding `kCameraUniformBufferSizeBytes = 14,704` B (`14,720` B planar — `1,664` B below the 16 KB universal floor).
   - Encode spot cones as two IEEE-754 `f16` scalars (`cosOuter`, `invCosSpan`) inside `packedCones`; `packedCones == 0u` bypasses spot evaluation completely so omnidirectional point lights and all existing goldens remain bit-identical.
   - Reuse the existing `pointLights[64]` array and `ClusterLightData` 64-bit sphere masks across both Forward PBR and Deferred Resolve — adding **zero** new render passes, descriptor sets, or shader variants.

2. **Runtime-owned `DynamicLightHost` and `WindHost` exposed via additive C ABI v1.20 (`ILightView` / `IWindView`).**
   - `DynamicLightHost` follows `WaterHost`/`DecalHost` (`ADR 0318`): atomic per-frame immediate-mode submission of dynamic point/spot lights (merged with static scene lights up to 64 via deterministic `(priority desc, distanceSq asc, index asc)` truncation) plus optional per-frame sun/fog atmosphere overrides.
   - `WindHost` follows `LodHost` (`ADR 0320`): `AssetGuid`-keyed `MeshWindProfile` registration (automatically inherited across `MeshLodGroup` LOD0/1/2) plus per-frame `GlobalWindState`. This works immediately on all existing cooked glTF/GLB assets without introducing a `v16` material artifact schema.

3. **Zero-variant vertex wind via `PbrPushConstants` (112 → 128 B) and `instanced_shadow.slang` push-constant headroom.**
   - Append `{windAmplitude, windHeightAnchor, windFrequency, _windPad}` (`16` B) at offset `112` of `PbrPushConstants` (exact 128 B Vulkan floor), leaving `PbrClearcoat`/`PbrSheen`/`PbrAnisotropic` untouched.
   - Evaluate a shared root-anchored cantilever sway function (`shaders/common/vegetation_wind.slang`, zero displacement for `localPos.y <= heightAnchor`, per-instance phase from `objectToWorld` translation) in primary `PbrDirectLit` (non-instanced and Spec 0247 instanced) and `instanced_shadow.slang` (using `32` B of existing push-constant headroom: `96` B / `112` B `<= 128` B).
   - Route wind-active directional shadow casters (`windAmplitude > 0 && windStrength > 0`) through the 1-or-N-instance `instanced_shadow` path so foliage shadows stay synchronized with geometry with zero new shader variants and zero extra draw calls.

## Consequences

### Positive

- Unlocks dynamic combat lights (muzzle flashes, explosions), aimed spotlights (floodlights, headlights), runtime dusk/storm/night sun & fog transitions, and organically swaying instanced foliage with matching shadows across both Forward and Deferred paths.
- Adds **0** shader variants (`ADR 0238`), **0** new render passes, **0** new descriptor bindings, **0** extra draw calls, **0** material schema bumps, and **0 B** steady-state managed allocation (`GC = (0,0,0)`).
- Stays strictly within Vulkan 1.0 universal limits (`14,720 <= 16,384` B UBO; `128 <= 128` B push constants) for both Windows and Android.

### Negative / Trade-offs

- `PbrPushConstants` reaches the exact 128-byte Vulkan minimum guarantee (`0` B remaining headroom); any future per-material parameter on `PbrDirectLit` will trigger moving material parameters to a per-material uniform buffer (as already noted for `PbrSheen` in `ADR-0081`).
- Dynamic local lights share the 64-light clustered cap with static scene lights and do not cast individual local shadows beyond the existing single `localShadowPointSlot`.
- Spot-light cluster culling reuses the enclosing sphere `(position, range)`, which is conservative (never misses a lit cluster) but slightly looser than tight cone-frustum culling for narrow long-range spotlights.

## Alternatives Considered

- **Introduce a new storage buffer (SSBO) descriptor binding for local lights and wind:** Rejected — requires pipeline layout changes across ~20+ shaders and violates Phase 1 minimalism while `CameraUniform` still has `2,720` B of guaranteed UBO space.
- **Compile separate `*_wind` vertex shader variants:** Rejected — multiplies SPIR-V variants contrary to `ADR 0238` without measurable GPU gain over an early-return `if (windAmp <= 0.0 || windStrength <= 0.0) return worldPos;` guard.
- **Add `wind_sway` fields to `.material.txt` (`source v16` / `artifact v15`):** Rejected — couples gameplay/weather sway tuning to offline asset cooking and forces re-cooking existing glTFs; runtime `MeshWindProfile` registration decouples wind tuning from cooked artifacts and composes cleanly with `MeshLodGroup`.
