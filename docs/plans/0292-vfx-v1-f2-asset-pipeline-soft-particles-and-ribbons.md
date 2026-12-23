# Plan 0292 — VFX System V1 (F2): `type=vfx` Asset Cooking & Catalog Pipeline, Flipbook Frame Blending, Depth Soft Particles & CPU Ribbon/Trail

- **Status:** Draft (Pending Human Review)
- **Spec:** [Spec 0292](../specs/0292-vfx-v1-f2-asset-pipeline-soft-particles-and-ribbons.md)
- **ADR:** [ADR 0328](../adr/0328-vfx-catalog-cooking-depth-soft-particles-and-cpu-ribbon-trails.md)
- **Date:** 2026-12-23

## 1. Ordered Task Breakdown & File List

### Milestone 1 — `.avfx` v2, Native `.vfx.json` Cooking & `type=vfx` Catalog
- `src/asset_system/include/atlantis/asset_system/vfx_artifact.h` & `src/asset_system/src/vfx_artifact.cpp`: `.avfx` v2 fields (`flipbookBlend`, `softFadeMeters`, `VfxRenderMode::Ribbon`, ribbon parameters), backward-compatible v1+v2 decode, and `makeRibbonTrailProgram()`.
- `src/asset_system/include/atlantis/asset_system/vfx_metadata.h` & `src/asset_system/src/vfx_metadata.cpp`: `.avfx.meta.txt` sidecar parser/serializer (`atlantis_vfx_metadata_version: 1`).
- `src/asset_system/include/atlantis/asset_system/vfx_source.h` & `src/asset_system/src/vfx_source.cpp`: Core-only strict `.vfx.json` (`atlantis.vfx/1`) parser.
- `src/asset_system/include/atlantis/asset_system/cook_vfx.h` & `src/asset_system/src/cook_vfx.cpp`: `cookVfx()` writing `.avfx` + `.avfx.meta.txt` atomically.
- `src/asset_system/include/atlantis/asset_system/load_vfx.h` & `src/asset_system/src/load_vfx.cpp`: `loadVfxProgram()` reading cooked `.avfx` verified against sidecar metadata & catalog record.
- `src/asset_system/include/atlantis/asset_system/asset_catalog_source.h`, `src/asset_system/src/asset_catalog_source.cpp`, `src/asset_system/src/asset_catalog.cpp`, `src/authoring/src/authoring_session.cpp`, `src/runtime/src/scene_load.cpp`, `src/runtime/asset_host.cpp`: add `CatalogAssetType::Vfx` (`type=vfx`); `AssetHost` safely skips `Vfx` to preserve `atlantis.remote/1` unchanged.
- `src/tools/asset_cooker/cook_command.h`, `src/tools/asset_cooker/cook_command.cpp`, `src/tools/asset_cooker/main.cpp`: add `--kind=vfx` cook mode.
- `src/asset_system/CMakeLists.txt`: add new source files and `atlantis_add_vfx_asset()`.
- `assets/vfx/impact_metal.vfx.json`, `assets/vfx/ribbon_trail.vfx.json`, `assets/CMakeLists.txt`, `assets/asset_catalog.txt`: commit reference authored VFX assets and build declarations.

### Milestone 2 — Depth Transition, Shaders & Renderer (`Flipbook Blend`, `Soft Particles`, `Ribbons`)
- `src/vulkan_backend/src/resource_state_mapping.cpp`: add `DepthAttachmentReadOnly -> ShaderRead` barrier mapping.
- `shaders/vfx_particle/vfx_particle.slang`: extend `VertexInput` with `loc 6 float4 nextUvAndParams` and smooth flipbook cross-fade.
- `shaders/vfx_particle_soft/vfx_particle_soft.slang`: depth-sampling soft particle variant (`binding 1 spriteTexture`, `binding 2 depthImage`, exact `fragCoord.z >= sceneDepth -> discard`, linear view-space depth soft fade).
- `shaders/vfx_ribbon/vfx_ribbon.slang` & `shaders/vfx_ribbon_soft/vfx_ribbon_soft.slang`: camera-facing CPU ribbon strip shaders (hard & soft depth-faded).
- `shaders/CMakeLists.txt`: register `vfx_particle_soft`, `vfx_ribbon`, `vfx_ribbon_soft` in `core runtime android`.
- `src/renderer/include/atlantis/renderer/vfx_particles.h`, `src/renderer/src/vfx_particles.cpp`, `src/renderer/src/renderer.cpp`: 80 B `VfxParticleInstance`, 48 B `VfxRibbonVertex`, hard ribbon recording in `drawBlends`, and optional `vfx_soft_particles` RenderGraph pass when `vfxParticles->hasSoftVfx()` is true.

### Milestone 3 — `VfxEvaluator`, `VfxHost`, Runtime Wiring & Additive C ABI v1.19
- `src/runtime/include/atlantis/runtime/vfx_evaluator.h` & `src/runtime/src/vfx_evaluator.cpp`: fractional flipbook cell/blend output, `softFadeMeters` propagation, and deterministic 60 Hz Ribbon ring-buffer evaluation (min-dist, max-interval, teleport break, arc-length UV, `Drain`/`Kill`).
- `src/runtime/include/atlantis/runtime/vfx_host.h` & `src/runtime/src/vfx_host.cpp`: per-view CPU ribbon tessellation with camera-parallel fallback, lazy soft-pass HDR target / copy pipeline / ribbon buffers, graceful degradation when depth is non-sampleable, and `registerProgramFromCatalog(...)`.
- `src/runtime/include/atlantis/runtime/runtime_application.h`, `src/runtime/src/runtime_application.cpp`, `src/runtime/src/frame_capture.cpp`: resolve F2 shader paths (`vfx_particle_soft`, `vfx_ribbon`, `vfx_ribbon_soft`, `hdr_copy`), wire `preserveSampleableDepth |= vfxHost_.hasSoftVfx()`, pass `extent` & `depthSampleable` to `vfxHost_.prepareForFrame`, and expose `registerVfxProgramAsset(AssetGuid)`.
- `src/runtime/capi/include/atlantis/runtime_capi/atlantis_runtime_capi.h` & `src/runtime/capi/src/runtime_capi.cpp`: additive `atlantis_rt_vfx_register_program_asset(...)` in C ABI v1.19.

### Milestone 4 — C# Engine, Authoring, CLI, MCP & Avalonia Editor
- `src/csharp/Atlantis.Engine/IVfxView.cs`, `VfxInterop.cs`, `GameHost.cs`: add `RegisterProgramAsset(AssetGuid)` (live & headless).
- `src/csharp/Atlantis.Vfx.Authoring/VfxDocument.cs`, `VfxModuleRegistry.cs`, `VfxBinaryCompiler.cs`, `VfxCpuSimulator.cs`, `VfxAuthoringSession.cs`: F2 fields (`FlipbookBlend`, `SoftFadeMeters`, `Ribbon` + ribbon parameters), `ribbon_trail` built-in template, `.avfx` v2 byte-exact compiler, and deterministic ribbon simulation.
- `src/editor_app/Atlantis.Editor.Model/VfxEditorWorkspaceModel.cs` & `src/editor_app/Atlantis.Editor/VfxEditorWindow.cs`: inspect/author soft fade, flipbook blend, and ribbon trail template.

### Milestone 5 — Tests & Verification
- `tests/asset_system/vfx_artifact_tests.cpp`: `.avfx` v2 round-trip, v1 backward-compat decode, `.vfx.json` native parser, `cookVfx`/`loadVfxProgram`, and catalog cooking tests.
- `tests/runtime/vfx_runtime_cpu_tests.cpp`: flipbook blend math, ribbon trail / teleport break / camera-parallel fallback / `Drain` & `Kill`, graceful soft degradation.
- `tests/renderer/vfx_particle_gpu_tests.cpp`: Vulkan Fatal `VVL=0` Forward & Deferred tests for Soft Particles wall intersection, Flipbook 2x2 frame blending, Ribbon trail strip, and Water + VFX coexistence.
- `tests/runtime/capi/runtime_capi_tests.cpp`: live catalog `atlantis_rt_vfx_register_program_asset` GPU capture (`VVL=0`).
- `src/csharp/tests/Atlantis.Vfx.Tests/` & `src/csharp/tests/Atlantis.Engine.Tests/`: `.avfx` v2 parity, ribbon authoring/sim/CLI/MCP, and `RegisterProgramAsset` checks.

## 2. Verification Checklist Mapping

| Spec Requirement | Verification Target |
|---|---|
| R1 (`type=vfx` cook/catalog) | `atlantis_asset_system_tests [vfx]`, `atlantis_asset_cooker_tests`, `atlantis_asset_system_boundary_tests` |
| R2 (Flipbook Blend) | `atlantis_runtime_tests [vfx_cpu]`, `atlantis_renderer_gpu_tests [vfx_particle]` (`VVL=0`) |
| R3 (Depth Soft Particles) | `atlantis_renderer_gpu_tests [vfx_particle]` Forward & Deferred wall intersection (`VVL=0`) |
| R4 (CPU Ribbon / Trail) | `atlantis_runtime_tests [vfx_cpu]`, `atlantis_renderer_gpu_tests [vfx_particle]` Ribbon + Water coexistence (`VVL=0`) |
| R5 (Catalog C ABI & Co-Authoring) | `atlantis_runtime_capi_tests`, CTest `csharp:*` / `mcp:*` / `editor_app:*`, `.avfx` v2 byte-parity check |
| Regression Safety | `[fog]`, `[integrated_showcase]`, `[transparency]`, `[bloom]`, `[cutout]`, `[projected_decal]`, `[water_surface]` |
