# Spec 0341: GPU-Instanced Foliage & Groundcover Scatter System

- **Status:** Approved (slmao, 2026-12-27) | **Author:** slmao | **Created:** 2026-12-27
- **Plan:** [Plan 0341](../plans/0341-gpu-instanced-foliage-scatter.md) | **ADR:** [ADR 0375](../adr/0375-gpu-compute-culled-procedural-foliage-scatter.md) (`Accepted`)

## Summary

Adds a generic, opt-in GPU-driven foliage & groundcover scatter system (grass tufts, riverbank reeds, roadside weeds, field-edge stalks) powered by existing RHI compute dispatch + `drawIndexedIndirect`, rendering up to `65,536` visible multi-blade tufts in **1 indirect draw call** directly into the Deferred G-Buffer with thin-foliage class `6.0` (inheriting Spec 0336 Wave 14B WorldProbe back-face translucency GI, GTAO, shadows, contact shadows, Spec 0335 shoreline wetness, TAA, height fog, and synchronized `WindHost` wind waves) plus an additive **C ABI `v1.31`** and C# SDK surface (`IGameContext.Foliage`).

## Goals / Non-Goals

- **Goals:** Scatter dense, deterministic, non-swimming 3D groundcover across meadows, riverbanks, road shoulders, and field borders using 4 species density channels + 16-bit terrain height + terrain root-albedo tinting; `0` CPU per-instance cost and `0 B` steady-state per-frame CPU allocation; `0` extra render targets, `0` shadow-pass draws, and `0` cost when disabled; zero RHI/Vulkan backend changes; all 169 goldens and C ABI `v1.15`–`v1.30` untouched.
- **Non-Goals:** Shadow-map casting for individual grass blades; interactive unit-bending trails; Android compute scatter; custom per-species glTF foliage meshes in this phase (procedural multi-blade tuft geometry covers all 4 styles).

## Requirements

- **R1 — Compute Scatter & Frustum/Distance Culling (`shaders/foliage_scatter/foliage_scatter_cull.comp.slang`):**
  - Dispatched once per frame before `OpaqueRecords` only when `FoliageFieldHost` is active (`hasFoliageField()`).
  - Resets `DrawIndexedIndirectCommand` (`20 B`) via `fillBuffer(0)`; thread `0` writes `indexCount`, surviving cells atomically increment `instanceCount` (`InterlockedAdd`) up to `maxInstances` (clamped `<= 65,536`).
  - Evaluates a camera-centered world-snapped candidate grid (`floor(camXZ / gridSpacing) * gridSpacing`, `256×256` default window) with deterministic per-cell hash jitter so tufts never swim or pop as the camera moves.
  - Samples `heightMaskMap@1` (`Rgba8Unorm`: manual 4-tap bilinear 16-bit RG height over `[heightMinY, heightMaxY]`, A = global exclusion mask), `densityMap@2` (`Rgba8Unorm`: 4 independent species density channels `R/G/B/A`), and `groundAlbedoMap@3` (`Rgba8Srgb`: terrain root color).
  - Selects species by highest active density threshold, applies frustum clip culling (with bounding margin) and smooth distance height-shrink over `[fadeStartMeters, maxDistanceMeters]`, and appends compact `32 B` `FoliageInstanceGpu` records (`worldPos`, `yaw`, `width`, `height`, `packedRootColor`, `packedTipColor`, `speciesStyleAndFade`, `windPhase`).
- **R2 — Single-Draw Procedural Multi-Blade Tuft Rendering (`shaders/foliage_scatter/foliage_scatter.slang`):**
  - Shared static procedural 3-blade crossed/segmented tapered tuft mesh (`27` vertices, `45` indices = `15` triangles per tuft, `~1.3 KB` VB+IB) with `uv.y ∈ [0, 1]` root-to-tip bend profile and `bladeStyle` shaping (`0` meadow tuft, `1` tall slender riverbank reed, `2` broad roadside weed, `3` field-edge wheat/rye cluster).
  - Vertex shader (`kVertexStorageBufferBinding = 9`) transforms each tuft in world space, applies synchronized `camera.vegetationWind` traveling gusts + tip flutter pinned at `uv.y = 0`, blends root albedo toward sampled terrain color (`rootTerrainBlend`), and tilts normals toward terrain-up (`normalUpBias`) for seamless ground lighting.
  - Deferred fragment variant (`foliage_scatter/deferred`) writes directly into `OpaqueRecords` inside the existing `OpaqueProbe` pass (`materialClass = 6.0` for Wave 14B foliage back-face GI, root-to-tip AO `lerp(rootAo, 1.0, uv.y)`, `CullMode::None`). Optional Forward variant (`foliage_scatter/forward`) supports `RenderPath::Forward`.
- **R3 — RenderGraph & Renderer Integration (`src/renderer/`):**
  - Add `DeferredFoliageScatterInput` on `DeferredFrameInput` (and optional Forward hook in `Renderer::drawFrame()`).
  - Record `FoliageScatterCull` compute pass right before `OpaqueRecords` with explicit `ComputeWrite -> IndirectArgumentRead | ShaderRead` buffer barriers via RenderGraph; issue single `cmd.drawIndexedIndirect(*indirectBuffer, 0)` inside `OpaqueRecords` (`0 B` extra RT, `0` extra render passes). Skip in planar reflection and shadow passes.
- **R4 — Runtime `FoliageFieldHost`, C ABI `v1.31` & C# SDK:**
  - Add `FoliageFieldHost` (`src/runtime/{include/atlantis/runtime,src}/foliage_field_host.*`): validates config/maps (`2..4096`), uploads height/density/albedo maps once on registration, maintains fixed-size `FoliageInstanceGpu` + `IndirectStorage` buffers (`<= 2.1 MB`), updates only the `256 B` uniform buffer per frame (`0 B` steady-state CPU alloc), and releases cleanly on shutdown.
  - Bump `ATLANTIS_CAPI_VERSION_MINOR = 30u`; add `AtlantisFoliageSpeciesV1`, `AtlantisFoliageFieldV1`, `atlantis_rt_set_foliage_field`, `atlantis_rt_clear_foliage_field` (`v1.15`–`v1.30` untouched).
  - Add C# `FoliageSpecies`, `FoliageFieldConfig`, `IFoliageFieldView` (`EmptyFoliageFieldView`, `HeadlessFoliageFieldView`) on `IGameContext.Foliage` + native bridge (`_abiMinor >= 31u`).

## Architectural Impact

Zero RHI/Vulkan backend changes (reuses Spec 0256 compute + Spec 0292 `IndirectStorage`/`drawIndexedIndirect` + Spec 0336 G-Buffer foliage class `6.0`). Adds 1 compute shader (`18 → 19`) and 3 graphics SPIR-Vs (`1` VS + `2` FS; `0` Android change), `FoliageFieldHost` in Runtime, optional scatter hook in Renderer, and C ABI `v1.31` / C# SDK surface. Rationale in [ADR 0375](../adr/0375-gpu-compute-culled-procedural-foliage-scatter.md).

## Verification & Risks

- **Tests:** `spirv-val` + updated `shader_manifest_tests` (`<= 66` VS, `<= 272` total graphics, `<= 19` compute, `67` Android unchanged); `FoliageFieldHost` validation unit tests; Fatal-VVL GPU test verifying compute scatter, indirect draw, Deferred G-Buffer foliage class `6.0` + wind sway + distance fade + clear; C11 `v1.31` + `project_model` `1.30.` + C# `HeadlessFoliageFieldView` (`0 B` alloc); all 169 goldens unchanged; live Tidefront V0.10 integration (Fatal VVL `0` errors, RenderDoc, screenshots).
- **Risks:** Overdraw if `gridSpacing` is too tight or `maxDistance` too large (mitigated: smooth distance shrink fade + `65,536` hard cap + frustum culling); high-altitude RTS overview visibility (mitigated: species-configurable `maxDistanceMeters` up to `220 m` with gradual taper).
