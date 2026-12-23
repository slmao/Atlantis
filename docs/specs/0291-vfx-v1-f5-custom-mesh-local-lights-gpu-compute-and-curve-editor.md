# Spec 0291 — VFX System V1 (F5): Custom StaticMesh Particles, Local Point-Light Illumination, GPU Compute Particle Simulation with Depth-Buffer Collision, and Editor Curve/Gradient & Overdraw Authoring

- **Status:** Draft (implementing per user directive `继续F5` on `feat/0291-vfx-v1-f5-custom-mesh-local-lights-gpu-compute-and-curve-editor`; renumber on rebase if merged after main's Spec 0287/ADR 0324)
- **Author:** Antigravity
- **Date:** 2026-12-24
- **Depends on:** Spec 0287 (VFX V1 F0/F1+), Spec 0288 (F2), Spec 0289 (F3), Spec 0290 (F4), Spec 0251 (Vertex Storage Buffer), Spec 0256 (Windows Compute Pipelines)
- **Related ADR:** [ADR 0328](../adr/0328-vfx-custom-mesh-local-lights-gpu-compute-and-depth-collision.md)
- **Related Plan:** [Plan 0291](../plans/0291-vfx-v1-f5-custom-mesh-local-lights-gpu-compute-and-curve-editor.md)

---

## 1. Problem

After F4 (`Spec 0290`), Atlantis has deterministic CPU curl/vortex forces, analytic horizontal-plane collision, procedural 3D mesh particles (`Cube`/`Octahedron`/`Shard`/`Ring`), and entity-attached runtime VFX. Four key production-quality gaps remain:

1. **Procedural-only 3D meshes:** Artists cannot reference authored glTF/static `.mesh` assets from `AssetCatalog` for 3D mesh particles (such as dimpled rocks, debris chunks, runes, or weapon fragments).
2. **Directional-only VFX lighting:** Existing VFX shaders (`vfx_particle`, `vfx_particle_soft`, `vfx_ribbon`, `vfx_ribbon_soft`, `vfx_mesh`) evaluate directional lights and sky SH irradiance but ignore the up-to-64 scene `PointLightGpu` entries already present in `CameraUniform` at binding 0.
3. **CPU-only simulation ceiling & single-plane collision:** High-density ambient or combat effects (4k–65k embers, rain, ash, sparks) and real 3D geometry collision (bouncing off arbitrary scene meshes/walls/spheres) require GPU compute simulation reading the live scene depth buffer without CPU readback.
4. **Curve/gradient authoring & overdraw budgets:** `sizeOverLifeLut` and `colorOverLifeLut` are edited only indirectly in `VfxEditorWindow`, and `VfxBatchVerifier` does not yet report estimated peak screen overdraw or Desktop/Mobile budget verdicts.

---

## 2. Goals and Non-Goals

### Goals

- **R1 — `.avfx` v5 Binary Schema & Official F5 Catalog Assets:**
  - Bump `kVfxArtifactSchemaVersion` to `5U` with an additive 24-byte per-emitter F5 tail (`simulationTier`, `depthCollisionMode`, `reservedF5`, `depthCollisionThickness`, `customMeshAssetGuid[16]`), keeping lossless backward-compatible decode of `.avfx` v1/v2/v3/v4.
  - Validate F5 invariants identically in C++ (`Atlantis::AssetSystem`) and C# (`Atlantis.Vfx.Authoring`): `GpuCompute` is valid for sprite render modes (`Billboard` / `StretchedBillboard`) without child sub-emitters; `customMeshAssetGuid` is non-nil only when `renderMode == Mesh`; `Mesh` emitters must specify either a non-`None` `meshShape` or a non-nil `customMeshAssetGuid`.
  - Add 2 committed official F5 catalog assets (`assets/vfx/gpu_ember_storm.vfx.json` and `assets/vfx/custom_mesh_barrage.vfx.json`) and verify 7/7 SHA-256 bit-for-bit C++/C# `.avfx` v5 parity.
- **R2 — Local Scene Point-Light Illumination (`ZERO` new descriptor bindings):**
  - Introduce shared `shaders/vfx_common/vfx_lighting.slang` included by all VFX shaders (`vfx_particle`, `vfx_particle_soft`, `vfx_ribbon`, `vfx_ribbon_soft`, `vfx_mesh`, `vfx_gpu_particle`).
  - Accumulate all nearby `camera.pointLights[0..min(pointLightCount, 64))` using Atlantis's existing linear range attenuation (`clamp(1 - dist / range, 0, 1)`), with wrap diffuse + translucent backlight scatter for sprites/ribbons and Lambert + Blinn-Phong specular glint for 3D mesh particles.
- **R3 — Custom StaticMesh Particle Resolution & Caching:**
  - `VfxHost` resolves non-nil `customMeshAssetGuid` through `Atlantis::AssetSystem::loadStaticMesh` using the runtime's `AssetCatalog`, converts vertices to 32 B `VfxMeshVertex` and indices to `uint32_t`, lazily uploads and caches GPU vertex/index buffers by `AssetGuid` (`0 B` when unused), and falls back cleanly to procedural `meshShape` (or `Cube`) when catalog/mesh data is unavailable.
- **R4 — RenderGraph-Native GPU Compute Particle Simulation & Screen-Space Depth-Buffer Collision:**
  - Add minimal RHI/Vulkan backend support for compute-to-vertex SSBO consumption: `rhi::ResourceState::VertexStorageRead` (`VK_PIPELINE_STAGE_VERTEX_SHADER_BIT | VK_ACCESS_SHADER_READ_BIT`) and allowing `BufferPurpose::StorageReadWrite` in `bindStorageBuffer()`.
  - Add `shaders/vfx_gpu/vfx_gpu_sim.comp.slang` (`[numthreads(64,1,1)]`) and `shaders/vfx_gpu/vfx_gpu_particle.slang` (`VERTEX_STORAGE_BUFFER` at binding 9).
  - Execute `vfx_gpu_sim` and `vfx_gpu_particles` inside `Renderer::drawFrame()` RenderGraph only when `vfxParticles->hasGpuComputeVfx()` is true (`0 B`, `0` passes when unused; `VVL=0` on both Forward and Deferred).
  - Support GPU-side curl turbulence, vortex swirl/pull, analytic plane collision, and live **screen-space depth-buffer collision** (`Off`/`Bounce`/`Kill` with finite-difference surface normal reconstruction and configurable `depthCollisionThickness`).
  - Provide deterministic CPU simulation fallback automatically when compute is unsupported (e.g. headless/Android/non-compute devices) and in `VfxCpuSimulator`.
- **R5 — Editor Curve/Gradient Authoring, Overdraw/Tier Budget Verifier & Hot-Reload Export:**
  - Extend `VfxAuthoringSession` with curve/gradient LUT transaction helpers (`sizeOverLifeLut`, `colorOverLifeLut`), `VfxBatchVerifier` / `Atlantis.Vfx.Cli` with estimated peak overdraw and Desktop/Mobile platform budget checks, and Avalonia `VfxEditorWindow` with interactive 2D Size-Over-Life curve canvas, Color/Alpha gradient bar editor, F5 inspector controls, budget badge, and atomic `.avfx` hot-reload export.
  - Preserve zero new NuGet packages, frozen `AtlantisVfxCommand` (128 B) / `AtlantisVfxStats` (64 B), `atlantis.remote/1`, and closed 8-tool `Atlantis.Mcp` `vfx.*` tier.

### Non-Goals

- GPU-driven indirect draw compaction (`vkCmdDrawIndexedIndirect`) or GPU sub-emitter event queues (deferred to a future phase; F5 uses fixed-capacity vertex-culled SSBO instancing with zero CPU readback).
- Signed-distance-field (SDF) world collision or full PBR metallic/roughness material binding on VFX meshes.
- Linux CI or Android GPU compute simulation (Android cleanly uses the CPU fallback path).

---

## 3. Architectural Impact

- **RHI (`src/rhi`):** Additive `rhi::ResourceState::VertexStorageRead` enum value only. No new `CommandList` or `Device` virtual methods.
- **Vulkan Backend (`src/vulkan_backend`):** `planBufferTransition` handles `VertexStorageRead`; `VulkanCommandList::bindStorageBuffer` accepts `BufferPurpose::StorageReadWrite` alongside `BufferPurpose::Storage`.
- **AssetSystem (`src/asset_system`):** Remains Core-only. `.avfx` v5 adds 24 bytes per emitter with full v1–v4 decode compatibility.
- **Shaders (`shaders/`):** Adds `shaders/vfx_common/vfx_lighting.slang`, `shaders/vfx_gpu/vfx_gpu_sim.comp.slang` (Windows compute + runtime group), and `shaders/vfx_gpu/vfx_gpu_particle.slang`.
- **Renderer (`src/renderer`):** Additive `VfxGpuDispatch` / `VfxGpuDrawBatch` on `VfxRenderInput` and optional RenderGraph passes `vfx_gpu_sim` + `vfx_gpu_particles` (`0 B` / `0` passes when unused).
- **Runtime (`src/runtime`):** `VfxHost` adds custom `.mesh` GPU cache and GPU compute emitter pool (`VfxGpuEmitterSlot`) with automatic CPU fallback. C ABI `v1.19` struct sizes and signatures remain unchanged.
- **Authoring / CLI / Editor (`src/csharp`, `src/editor_app`):** Pure managed .NET 10 + Avalonia 2D primitives; zero new NuGet packages.
- **ADR:** Recorded in [ADR 0328](../adr/0328-vfx-custom-mesh-local-lights-gpu-compute-and-depth-collision.md).

---

## 4. Verification Criteria

1. C++ & C# `.avfx` v5 codec tests pass including v1/v2/v3/v4 backward-compatible decode, F5 validation error rejection, and 7/7 SHA-256 bit-for-bit parity across all official VFX assets.
2. Live Vulkan GPU tests (`atlantis_vulkan_backend_gpu_tests [vfx_particle]`) verify with `VVL=0` on both Forward and Deferred:
   - Local point-light illumination visibly brightens lit sprite and 3D mesh particles compared to dark unlit baseline.
   - Custom StaticMesh (`pbr_dimpled_sphere`) particles render cleanly.
   - GPU Compute simulation (`vfx_gpu_sim` + `vfx_gpu_particles`) simulates thousands of particles with zero CPU readback, responds to screen-space depth-buffer collision (`Bounce`/`Kill`), and produces non-empty visible pixels on Forward & Deferred.
3. Live `atlantis_runtime_capi_tests [entity_lifecycle]` and `atlantis_runtime --vfx-preview` verify `gpu_ember_storm.avfx` and `custom_mesh_barrage.avfx` end-to-end on Forward & Deferred with `VVL=0`.
4. Full golden image regression (`atlantis_image_regression_tests` & `atlantis_image_regression_gpu_tests`), C# CTests (`ctest -R "^csharp:"`), `Atlantis.Vfx.Tests`, `Atlantis.Engine.Tests`, `Atlantis.Editor.Tests`, `Atlantis.Mcp.Tests`, and package/C# rules pass cleanly in Debug and Release (`/O2 /W4 /WX /w14062`).
