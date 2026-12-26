# ADR 0355: Inline Water Screen-Space Reflections, Prefiltered Cubemap Fallback & Additive C ABI `v1.25`

- **Status:** Accepted
- **Date:** 2026-12-27
- **Deciders:** Human Maintainer
- **Acceptance:** Human maintainer joint sign-off (2026-12-27); `feat/0313-0315-terrain-water-contact-shadows`
- **Related Spec:** [Spec 0321](../specs/0321-water-surface-ssr-ibl-reflection-and-ripples.md)

## Context

`water_surfaces` (Spec 0281 / ADR 0318) renders water planes in a dedicated post-decal/pre-transparent linear-HDR RenderGraph pass that already reads pre-water HDR `sceneColor` (`binding 1`) and full-resolution opaque `depthImage` (`binding 2`). Currently it evaluates reflections solely via diffuse 9-band SH irradiance, producing no inverted reflections of bridges, trees, or shoreline buildings and ignoring active HDR skyboxes. We need high-fidelity water reflections across both Deferred and Forward paths on Windows and Android without doubling scene geometry draws or expanding fullscreen VRAM budgets.

## Decision

1. **Evaluate water Screen-Space Reflections (SSR) inline inside `shaders/water_surface/water_surface.slang`**, ray-marching the already-bound `depthImage` (24 linear steps with IGN jitter + 5 binary refinement steps, near-plane clipping, distance-scaled thickness, and `hitWorldPos.y >= P_w.y - 0.15` elevation guard) and sampling pre-water linear HDR `sceneColor`, gated on `reflectionStrength > 0.0`.
2. **Bind the scene's prefiltered environment cubemap at `binding 3`** (`sampledTextureBindingCount`: `2u → 3u`) using `kWaterSurfaceFlagHasEnvironment` (`bit 0` of `WaterSurfacePushConstants::flags`) for crisp sky/horizon reflection fallback when SSR misses; bind a lazy `1×1×6` RGBA8 fallback cubemap (`24 B` VRAM) owned by `WaterHost` whenever `environmentLighting == nullptr` to avoid shader permutation splits while remaining 100% VVL-clean.
3. **Widen `WaterSurfaceGpuRecord` (`176 B → 192 B`)** with trailing `float4 reflectionParams` and upgrade ripple normals to a distance-attenuated 2-band domain-warped pattern when `reflectionStrength > 0.0`, preserving exact legacy behavior when `reflectionStrength == 0.0`.
4. **Expose reflection parameters via additive C ABI `v1.25`** (`AtlantisWaterSurfaceV2` + `atlantis_rt_set_water_surfaces_v2`) and optional trailing parameters on `Atlantis.Engine.WaterSurface`, leaving `v1.15` `AtlantisWaterSurface` and `atlantis_rt_set_water_surfaces()` binary-identical.

## Consequences

### Positive

- Zero new RenderGraph passes, zero new fullscreen VRAM targets (`24 B` lazy dummy cube only), zero new shader manifest entries, and zero RHI/Vulkan Backend changes.
- Works uniformly across Deferred, Forward, Windows, and Android (pure Vulkan 1.0 Core SPIR-V `OpCapability Shader`).
- Reflects all pre-water scene geometry (static, instanced, skinned, terrain, decals, skybox) automatically regardless of water elevation or count.
- 100% backward-compatible with `v1.15` C ABI callers and existing water goldens/tests (`reflectionStrength == 0.0` takes the unmodified path).

### Negative / Trade-offs

- Screen-space reflection cannot see geometry occluded from the primary camera or outside the viewport (smoothly masked via `8%` edge fade into the prefiltered skybox cubemap).
- Adds per-water-pixel depth texture fetches when `reflectionStrength > 0.0` (bounded by 24 linear + 5 binary steps with early exit).

## Alternatives Considered

- **Second-pass Planar Reflection for water:** Doubles scene draw submission, adds multi-MB HDR+depth targets, and breaks on rivers with varying heights or sloped rapids.
- **Routing water through Wave 11A `SpecularGi` compute pass (Spec 0309):** Windows-Deferred-only, runs before water geometry exists, and cannot reflect on Forward/Android.
- **Two `water_surface` pipelines (with/without cubemap):** Unnecessary shader/pipeline duplication compared to a `24 B` fallback `1×1×6` cubemap + push-constant flag.
