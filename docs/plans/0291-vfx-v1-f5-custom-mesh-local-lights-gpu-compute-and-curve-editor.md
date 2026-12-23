# Plan 0291 — VFX System V1 (F5) Implementation & Verification Plan

- **Spec:** [Spec 0291](../specs/0291-vfx-v1-f5-custom-mesh-local-lights-gpu-compute-and-curve-editor.md)
- **ADR:** [ADR 0328](../adr/0328-vfx-custom-mesh-local-lights-gpu-compute-and-depth-collision.md)
- **Branch:** `feat/0291-vfx-v1-f5-custom-mesh-local-lights-gpu-compute-and-curve-editor`

---

## Ordered Task Breakdown

1. **Governance Docs:** Author Spec 0291, Plan 0291, ADR 0328, and register row `0291` in `docs/specs/README.md`.
2. **RHI & Vulkan Backend (ADR 0328 D2):**
   - Add `rhi::ResourceState::VertexStorageRead` in `src/rhi/include/atlantis/rhi/types.h`.
   - Map `VertexStorageRead` in `planBufferTransition()` (`src/vulkan_backend/src/resource_state_mapping.cpp`).
   - Permit `BufferPurpose::StorageReadWrite` in `VulkanCommandList::bindStorageBuffer()` (`src/vulkan_backend/src/vulkan_command_list.cpp`).
3. **`.avfx` v5 Codec & Catalog Assets (`Atlantis::AssetSystem`, `assets/`):**
   - Add `VfxSimulationTier`, `VfxDepthCollisionMode`, `depthCollisionThickness`, `customMeshAssetGuid` (`std::array<std::byte, 16>`) to `vfx_artifact.h/.cpp` and `vfx_source.cpp`.
   - Keep `encodeVfxArtifactV1..V4` & backward-compatible decode of v1–v5.
   - Commit `assets/vfx/gpu_ember_storm.vfx.json` and `assets/vfx/custom_mesh_barrage.vfx.json`; register in `assets/asset_catalog.txt` (`entry_count: 115`) and `assets/CMakeLists.txt`.
4. **Shaders (`shaders/`):**
   - Add `shaders/vfx_common/vfx_lighting.slang` with directional + SH + 64-point-light sprite/ribbon & mesh illumination + height fog.
   - Update `vfx_particle`, `vfx_particle_soft`, `vfx_ribbon`, `vfx_ribbon_soft`, `vfx_mesh` to include `vfx_lighting.slang`.
   - Add `shaders/vfx_gpu/vfx_gpu_sim.comp.slang` and `shaders/vfx_gpu/vfx_gpu_particle.slang`; declare in `shaders/CMakeLists.txt`.
5. **Renderer (`Atlantis::Renderer`):**
   - Extend `VfxRenderInput` / `VfxMeshBatch` (`rhi::IndexType`, `VfxGpuSimDispatch`, `VfxGpuDrawBatch`, compute pipeline & buffers).
   - Add `recordVfxGpuSimPass` & `recordVfxGpuDrawPass` in `src/renderer/src/vfx_particles.cpp`.
   - Wire optional RenderGraph passes `vfx_gpu_sim` and `vfx_gpu_particles` in `src/renderer/src/renderer.cpp` (`0 B` / `0` passes when unused).
6. **Runtime (`Atlantis::RuntimeHost`):**
   - Extend `VfxHost` with catalog-backed custom StaticMesh GPU cache (32 B `VfxMeshVertex` + `uint32` indices, graceful fallback) and GPU compute emitter pool (`VfxGpuEmitterSlot` + `VfxGpuEmitterParams` SSBO + state/instance `StorageReadWrite` SSBOs, automatic CPU fallback when compute unsupported).
   - Wire `vfx_gpu_sim` / `vfx_gpu_particle` shader paths and asset catalog path from `RuntimeApplication` and `frame_capture.cpp`.
7. **C# Authoring, CLI & Avalonia Editor:**
   - Update `VfxDocument`, `VfxBinaryCompiler`, `VfxModuleRegistry`, `VfxAuthoringSession`, `VfxCpuSimulator`, `VfxBatchVerifier`, and `Atlantis.Vfx.Cli` for `.avfx` v5, F5 templates, curve/gradient edit helpers, and overdraw/tier budgets.
   - Update `VfxEditorWindow` with interactive 2D Size-Over-Life curve canvas, Color/Alpha gradient bar editor, F5 controls, budget badge, and atomic hot-reload `.avfx` export.
8. **Verification (Debug + Release + Live Vulkan GPU + Goldens):**
   - Unit & parity tests: `atlantis_asset_system_tests [vfx]`, `atlantis_runtime_tests [vfx]`, 7/7 SHA-256 C++/C# `.avfx` v5 parity, `Atlantis.Vfx.Tests`, `Atlantis.Vfx.Cli batch-verify`, `Atlantis.Engine.Tests vfx-headless`, `Atlantis.Editor.Tests`, `Atlantis.Mcp.Tests`.
   - GPU & C ABI tests: `atlantis_vulkan_backend_gpu_tests [vfx_particle]`, `atlantis_runtime_capi_tests [entity_lifecycle]`, live `--vfx-preview` PNG captures (`gpu_ember_storm.avfx` & `custom_mesh_barrage.avfx`, Forward & Deferred), `atlantis_image_regression_tests`, `atlantis_image_regression_gpu_tests`, `ctest -R "^csharp:"`, package & C# rule checks.
   - Release `/O2 /W4 /WX /w14062` build + full Release test sweep.
9. **Commit & Worktree Cleanup:** Commit cleanly on `feat/0291-...` and remove `D:\Atlantis-wt-vfx-f5`.
