# ADR 0383: SSBO-Backed Froxel Volumetric Fog, WorldProbe GI Coupling & In-Place Premultiplied HDR Composition

- **Status:** Accepted
- **Date:** 2026-12-28
- **Spec:** [Spec 0349](../specs/0349-froxel-volumetric-fog-and-light-beams.md)
- **Plan:** [Plan 0349](../plans/0349-froxel-volumetric-fog-and-light-beams.md)

## Context

Implementing real-time Froxel volumetric fog with directional CSM god-rays, local Spot/Point/Area light beams, and `WorldProbe` GI coupling in Atlantis requires four architectural decisions:

1. How the 3D froxel scattering and integrated volumes are stored in GPU memory without widening RHI or requiring Vulkan 1.1+ / 3D storage image extensions.
2. How the froxel grid resolution scales across desktop (`1080p`/`4K`) and headless CI (`320x180` Mesa `lavapipe`) within a strict `<= 16 MiB` VRAM cap.
3. How volumetric fog composites onto the linear HDR buffer without allocating an extra full-resolution RGBA16F render target or editing existing PBR/Deferred/Water shaders.
4. How runtime controls are exposed across C ABI `v1.36` and `Atlantis.Engine` while preserving zero-overhead opt-in semantics and Android compatibility.

## Decision

### D1 — Pure Vulkan 1.0 Flat SSBO Froxel Volumes (`uint2` Packed `fp16x4`)

Store `prevFroxelScattering`, `currFroxelScattering`, and `integratedFroxelGrid` as flat DeviceLocal `rhi::BufferPurpose::Storage` buffers (`uint2` per froxel = `8 B`, software-packed IEEE-754 `fp16x4` via existing 32-bit `packHalf2`/`unpackHalf2`). Perform manual trilinear interpolation in compute (temporal reprojection) and fragment (depth-aware compose) shaders.

- **Why:** Reuses Atlantis's existing Vulkan 1.0 compute and fragment SSBO bindings (`kMaxComputeBindings = 20`, `kFragmentStorageBufferBaseBinding = 10`) with **zero RHI, Vulkan Backend, or RenderGraph API changes** and **zero SPIR-V `Float16`/`Int16`/`StorageImage` capabilities**.

### D2 — Adaptive `8`-Aligned Grid Dimensions (`<= 128 x 72 x 64`, `<= 16 MiB`)

Size the froxel grid from the live viewport extent as `gridX = clamp(align8(ceil(W/12)), 32, 128)`, `gridY = clamp(align8(ceil(H/12)), 16, 72)`, `gridZ = 64` with exponential depth slicing `z(s) = zNear * pow(zFar / zNear, s / 64)`.

- **Why:** Bounds VRAM strictly to `13.50 MiB` (`<= 16 MiB`) at `1080p`–`4K` while dropping to `0.75 MiB` (`32 x 16 x 64`) on `320x180` headless CI (`lavapipe`), keeping software-Vulkan Debug Fatal-VVL CI fast (`< 50 ms`/frame) without a separate test-only code path.

### D3 — In-Place `AttachmentLoad::Load` + `ColorBlendMode::PremultipliedAlpha` Composition

Schedule `volumetric_fog_inject` -> `volumetric_fog_integrate` -> `volumetric_fog_compose` in `Renderer::render()` after opaque/SpecularGI/decals/water and before TAA/DoF/Bloom/OutputTransform. `volumetric_fog_compose` outputs `float4(inscatterRGB, 1.0 - transmittance)` with `ColorBlendMode::PremultipliedAlpha` and `AttachmentLoad::Load` directly onto the active linear HDR target (via `RenderGraph`'s existing Spec 0330 intra-graph `hdrAliasGroups` in-place handoff).

- **Why:** `PremultipliedAlpha` computes `src.rgb * 1 + dst.rgb * (1 - (1 - T)) = dst.rgb * T + inscatter`, delivering exact Beer-Lambert compositing on both **Deferred** and **Forward** paths with **`0 B` extra full-res HDR target VRAM**, zero full-res HDR copy, and zero edits to existing PBR/Deferred/Water/VFX shaders.
- **Shader budget:** Adds `+0` VS (reuses `ambient_occlusion/ao`), `+1` FS (`volumetric_fog/compose`, `VS+FS <= 274`), and `+2` CS (`volumetric_fog/inject`, `volumetric_fog/integrate`, `CS <= 21`). Android shader package stays `88/3`.

### D4 — Decoupled Opt-In Settings via `DynamicLightHost`, C ABI `v1.36` & `Atlantis.Engine`

Keep analytical `camera.fog` untouched and expose Froxel volumetric fog through `VolumetricFogSettings` on `DynamicLightHost`, additive C ABI `v1.36` (`AtlantisVolumetricFogV1`, `atlantis_rt_set_volumetric_fog`, `atlantis_rt_clear_volumetric_fog`), and `Atlantis.Engine` (`ILightingService.SetVolumetricFog`/`ClearVolumetricFog`).

- **Why:** Matches [ADR 0376](0376-analytic-area-lights-emissive-cards-and-surfel-bent-normal.md) and [ADR 0377](0377-filmic-output-transform-and-zero-ubo-sun-inscattering-fog.md), preserves 100% bit-identity and `0 B` VRAM when disabled, avoids touching `AssetSystem`/`Authoring`/`Remote`/`MCP`, and degrades gracefully on Android where volumetric shaders are not packaged.

## Consequences

- **Positive:** Pure Vulkan 1.0 portability; zero RHI/Backend/RenderGraph/PBR churn; works on Deferred and Forward; couples CSM shadows, 64 Point/Spot lights, local point shadow atlas, 16 Area Lights, and dual-cascade `WorldProbe` GI in one cohesive 3-pass pipeline.
- **Trade-offs:** Manual SSBO trilinear sampling uses 8 buffer loads instead of hardware 3D texture filtering (~`0.05–0.10 ms` extra ALU, well inside `0.75 ms` budget) in exchange for zero RHI 3D-image surface area. Transparent meshes/VFX rendered in later blend passes do not receive per-pixel partial froxel attenuation inside `volumetric_fog_compose` (acceptable for Phase 1; analytical/GI fog on VFX already exists from Spec 0336).

## Alternatives Considered

1. **Vulkan 3D Storage Images (`VK_IMAGE_TYPE_3D` + `VK_IMAGE_USAGE_STORAGE_BIT`):** Rejected because Atlantis RHI has no 3D texture/storage-image abstraction; adding it would touch RHI, Vulkan Backend, RenderGraph barriers, and descriptor pool budgets for a single consumer.
2. **Ray-marching Volumetric Fog in `deferred_resolve`:** Rejected because it would bloat all Deferred resolve shader permutations, exclude Forward rendering, and cost `> 2 ms` at `1080p` without temporal froxel reuse.
3. **Coupling Froxel density directly to `camera.fog.density`:** Rejected because existing scenes with analytical height fog (`fog_distance_demo`, `bistro`, golden tests) would either double-fog or break pixel-exact golden regression baselines.
