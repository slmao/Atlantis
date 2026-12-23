# Plan 0294 — VFX System V1 (F4) Implementation & Verification Plan

- **Status:** Draft
- **Spec:** [Spec 0294](../specs/0294-vfx-v1-f4-forces-collision-mesh-particles-and-entities.md)
- **ADR:** [ADR 0330](../adr/0330-vfx-forces-collision-instanced-mesh-particles-and-entity-attachment.md)

## Ordered Task Breakdown

1. **Worktree & Rebase (`main` `b1b137bd`):** Rebase F0/F1+/F2/F3 onto `b1b137bd`, bump VFX C ABI version cleanly to `v1.19` above `Spec 0286`'s `v1.18`.
2. **Governance Docs:** Write `Spec 0294`, `Plan 0294`, `ADR 0330`, register in `docs/specs/README.md`.
3. **AssetSystem `.avfx` v4 & Official Catalog Assets:**
   - `src/asset_system/include/atlantis/asset_system/vfx_artifact.h`
   - `src/asset_system/src/vfx_artifact.cpp` (`encodeVfxArtifactV3`, v4 codec, `makeArcaneVortexProgram`, `makeDebrisShatterProgram`)
   - `src/asset_system/src/vfx_source.cpp` (JSON parse for forces, collision, `onCollision`, `mesh`, `meshShape`, `meshScale`, `spinAxis`)
   - `assets/vfx/arcane_vortex.vfx.json`, `assets/vfx/debris_shatter.vfx.json`, `assets/asset_catalog.txt`, `assets/CMakeLists.txt`
4. **3D Mesh Particle Shader & Renderer Pass:**
   - `shaders/vfx_mesh/vfx_mesh.slang`, `shaders/CMakeLists.txt`
   - `src/renderer/include/atlantis/renderer/vfx_particles.h`, `src/renderer/src/vfx_particles.cpp`, `src/renderer/src/renderer.cpp`
5. **Runtime Evaluator, Mesh Host & Entity Attachment:**
   - `src/runtime/include/atlantis/runtime/vfx_evaluator.h`, `src/runtime/src/vfx_evaluator.cpp` (3D curl noise, vortex field, analytic plane bounce/kill + `OnCollision` sub-emitters, 3D quaternion tumble)
   - `src/runtime/include/atlantis/runtime/vfx_host.h`, `src/runtime/src/vfx_host.cpp` (procedural `Cube`/`Octahedron`/`Shard`/`Ring` GPU meshes, `vfx_mesh` pipelines, `PreparedVfxViewCpu` mesh batches, `collisionEvents` telemetry)
   - `src/runtime/include/atlantis/runtime/runtime_application.h`, `src/runtime/src/runtime_application.cpp`, `src/runtime/src/frame_capture.cpp` (`vfx_mesh` shader wiring + `attachVfxToEntity`/`detachVfxFromEntity` per-frame `WorldMatrix` sync + auto-drain on destroy/scene-switch)
6. **C ABI `v1.19` & C# `Atlantis.Engine` Entity Attachment:**
   - `src/runtime/capi/include/atlantis/runtime_capi/atlantis_runtime_capi.h`, `src/runtime/capi/src/runtime_capi.cpp` (`ATLANTIS_VFX_CMD_ATTACH_ENTITY` / `DETACH_ENTITY`, preserving exact 128 B / 64 B layouts)
   - `src/csharp/Atlantis.Engine/VfxTypes.cs`, `Interfaces.cs`, `GameHost.cs`, `Native/NativeTypes.cs` (`AttachToEntity`, `DetachFromEntity`, `VfxAttachmentRecord`)
7. **C# Authoring, Simulator, Batch Verifier, CLI & Avalonia Editor:**
   - `src/csharp/Atlantis.Vfx.Authoring/` (`VfxDocument.cs`, `VfxBinaryCompiler.cs`, `VfxModuleRegistry.cs`, `VfxAuthoringSession.cs`, `VfxCpuSimulator.cs`, `VfxBatchVerifier.cs`)
   - `src/csharp/Atlantis.Vfx.Cli/Program.cs`
   - `src/editor_app/Atlantis.Editor.Model/VfxEditor/VfxEditorWorkspaceModel.cs`, `src/editor_app/Atlantis.Editor/VfxEditor/VfxEditorWindow.cs`
8. **Tests & Full Debug + Release Verification:**
   - `tests/asset_system/vfx_artifact_tests.cpp`
   - `tests/runtime/vfx_host_tests.cpp`
   - `tests/vulkan_backend/vfx_particle_gpu_tests.cpp`
   - `tests/runtime/capi/runtime_capi_tests.cpp`, `tests/runtime/capi/capi_header_c11_test.c`
   - `tests/csharp/Atlantis.Vfx.Tests/Program.cs`, `tests/csharp/Atlantis.Engine.Tests/Program.cs`, `src/editor_app/tests/Atlantis.Editor.Tests/VfxEditorTests.cs`
9. **Commit, Worktree Cleanup & Report.**

## Verification Checklist

- [ ] Debug & Release build clean (`/O2 /W4 /WX /w14062`, 0 warnings/errors, `vfx_mesh` reflected cleanly at 32 B push constants + `vertex+fragment`).
- [ ] `atlantis_asset_system_tests "[vfx],[asset_catalog]"` passes (v4 round-trip, v1/v2/v3 backward compat, `OnCollision` DAG/depth validation, 2 new cooked assets).
- [ ] `atlantis_renderer_tests` and `atlantis_runtime_tests "[vfx],[cli]"` pass (curl noise, vortex, plane bounce/kill, `OnCollision` sub-emitters, 3D quaternion tumble, mesh batch extraction).
- [ ] `atlantis_vulkan_backend_gpu_tests "[vfx_particle],[water_surface],[projected_decal]"` passes on Forward & Deferred with lit+fogged 3D Mesh particles (`VVL=0`).
- [ ] `atlantis_runtime_capi_tests` (`[runtime_capi]~[gpu]` + `[entity_lifecycle]`) passes with cooked `debris_shatter.vfx.json` (`OnCollision` bounce + sub-emitter + mesh render) & `AttachToEntity` following a moved entity (`VVL=0`).
- [ ] Live `--vfx-preview` PNG capture on `arcane_vortex.avfx` and `debris_shatter.avfx` succeeds with `VVL=0`.
- [ ] C++ Cooker vs C# Compiler `.avfx` v4 **SHA-256 bit-for-bit parity** on all 5 official assets.
- [ ] `Atlantis.Vfx.Cli batch-verify --dir assets/vfx` passes 5/5.
- [ ] `atlantis_image_regression_gpu_tests "[fog],[integrated_showcase],[transparency],[bloom],[cutout]"` passes with 0 golden regressions.
- [ ] Non-live C# CTest sweep 100%, `Atlantis.Editor.Tests`, `Atlantis.Mcp.Tests` (`--vfx-mcp`), and `check_editor_app_packages.cmake` pass.
