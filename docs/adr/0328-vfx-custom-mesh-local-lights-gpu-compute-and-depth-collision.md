# ADR 0328 — VFX Custom StaticMesh Particles, Local Point-Light Shading, RenderGraph GPU Compute Simulation with Depth-Buffer Collision, and Editor Curve/Overdraw Authoring

- **Status:** Proposed (implementing with Spec 0291 / Plan 0291)
- **Date:** 2026-12-24
- **Extends:** ADR 0324, ADR 0325, ADR 0326, ADR 0327, ADR 0291, ADR 0294

---

## Context

F4 (`ADR 0327`) established procedural 3D mesh particles, analytic plane collision, curl/vortex forces, and entity attachment. Advancing Atlantis VFX to production density and scene lighting cohesion requires four bounded architectural decisions: (1) how custom static `.mesh` assets are addressed and cached without violating `AssetSystem`'s Core-only boundary, (2) how compute-simulated particle buffers synchronize into vertex shaders inside RenderGraph with `VVL=0`, (3) how VFX shaders evaluate scene point lights without adding descriptor bindings, and (4) how high-density GPU simulation coexists with deterministic CPU verification and mobile platforms.

---

## Decisions

### D1 — `.avfx` v5 Additive 24-Byte Emitter Tail & Core-Only Custom Mesh GUID Reference
- `kVfxArtifactSchemaVersion` bumps from `4U` to `5U` by appending a fixed 24-byte tail per emitter: `simulationTier` (1 B), `depthCollisionMode` (1 B), `reserved` (2 B), `depthCollisionThickness` (4 B float), and `customMeshAssetGuid` (16 B raw GUID).
- `Atlantis::AssetSystem` stays Core-only: `.avfx` stores only the 16-byte `AssetGuid` without loading mesh geometry during VFX decode. `VfxHost` in `Atlantis::RuntimeHost` resolves and lazily caches custom static meshes via `asset_system::loadStaticMesh()` against the active `AssetCatalog`, falling back to the emitter's procedural `meshShape` (or `Cube`) when missing.

### D2 — Compute-to-Vertex SSBO Synchronization via `ResourceState::VertexStorageRead`
- Instead of introducing `vkCmdDrawIndexedIndirect` and indirect-buffer RHI churn in Phase 1, GPU compute emitters write fixed-capacity packed 80-byte `VfxParticleInstance` records into a `BufferPurpose::StorageReadWrite` SSBO (dead slots write `centerWidth.w = 0.0` and are clip-culled in `vfx_gpu_particle.slang` vertex shader via `[[vk::binding(9, 0)]]`).
- RHI adds one enum value, `rhi::ResourceState::VertexStorageRead`, mapped in Vulkan Backend to `VK_PIPELINE_STAGE_VERTEX_SHADER_BIT` / `VK_ACCESS_SHADER_READ_BIT`, and `VulkanCommandList::bindStorageBuffer()` permits `BufferPurpose::StorageReadWrite`.
- Inside `Renderer::drawFrame()`, `vfx_gpu_sim` (compute pass reading `depthResource` as `ComputeShaderSampledRead` for screen-space depth-buffer collision and writing `gpuInstanceBuffer` as `ComputeShaderWrite`) and `vfx_gpu_particles` (graphics pass reading `depthResource` as `DepthAttachmentReadOnly` and `gpuInstanceBuffer` as `VertexStorageRead`) are emitted only when `vfxParticles->hasGpuComputeVfx()` is true (`0 B`, `0` passes when unused).

### D3 — Binding-Free Local Scene Point-Light Shading
- All VFX shaders include `shaders/vfx_common/vfx_lighting.slang` and evaluate `camera.pointLights[0..min(pointLightCount, 64))` directly from `CameraUniform` at binding 0 using Atlantis's existing linear range attenuation (`clamp(1 - dist / range, 0, 1)`). Zero new descriptor bindings or push-constant layout changes are introduced.

### D4 — Dual-Tier Simulation Coexistence & Zero-NuGet Curve/Overdraw Authoring
- Emitters declare `simulationTier: CpuDeterministic | GpuCompute`. `CpuDeterministic` remains the authoritative truth path for sub-emitters, ribbons, 3D meshes, and AI co-editing; `GpuCompute` targets high-density sprite emitters (up to 65,536 particles) on compute-capable Vulkan devices and transparently falls back to CPU simulation on non-compute/headless platforms.
- `VfxBatchVerifier` adds peak screen-coverage overdraw and Desktop/Mobile tier budget checks; `VfxEditorWindow` implements 2D curve and color/alpha gradient editing using pure Avalonia 2D primitives with zero new NuGet packages.

---

## Consequences

- Existing `.avfx` v1–v4 assets, C ABI `v1.19` binary layouts, `atlantis.remote/1`, `Atlantis.Mcp`'s 8-tool tier, and all 162 existing golden image tests remain unbroken.
- Both Forward and Deferred paths render lit local-point-light sprites/meshes, custom static meshes, and depth-colliding GPU compute particles with `VVL=0`.
