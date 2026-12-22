# Plan 0284 — VFX System V1 (F0 + F1) Implementation & Verification Plan

- **Status:** Approved
- **Spec:** [Spec 0284](../specs/0284-vfx-v1-f0-f1-foundation.md)
- **ADR:** [ADR 0321](../adr/0321-vfx-asset-program-cpu-evaluator-instanced-rendering-and-coauthoring.md)
- **Joint Review:** Approved (user directive, 2026-12-22, authorizing Spec 0284 + Plan 0284 + ADR 0321 through implementation, verification, and worktree cleanup)

## Ordered Task Breakdown

1. **Asset System `.avfx` Codec (`src/asset_system/`):**
   - Add `include/atlantis/asset_system/vfx_artifact.h` and `src/vfx_artifact.cpp`; wire into `src/asset_system/CMakeLists.txt`.
   - Unit tests: `tests/asset_system/vfx_artifact_tests.cpp` (`encodeVfxArtifact` / `decodeVfxArtifact`, invalid magic/version/NaN/capacity, `makeImpactMetalProgram()`).
2. **Shader & Renderer Particle Path (`shaders/`, `src/renderer/`):**
   - Add `shaders/vfx_particle/vfx_particle.slang` and register `"vfx_particle"` in `shaders/CMakeLists.txt`.
   - Add `include/atlantis/renderer/vfx_particles.h` and `src/vfx_particles.cpp`; integrate `VfxRenderInput` into `renderer.h`, `renderer.cpp`, `scene_render_pipeline.h`, `scene_render_pipeline.cpp`, `view_effects.cpp`, and `src/renderer/CMakeLists.txt`.
   - Verify `tests/renderer/module_boundary_tests.cpp` and `tests/renderer/scene_render_pipeline_tests.cpp`.
3. **Deterministic CPU Evaluator & Runtime `VfxHost` (`src/runtime/`):**
   - Add `include/atlantis/runtime/vfx_evaluator.h`, `src/vfx_evaluator.cpp`, `include/atlantis/runtime/vfx_host.h`, `src/vfx_host.cpp`; wire into `src/runtime/CMakeLists.txt`, `runtime_application.h/.cpp`, and **both** capture branches in `frame_capture.cpp`.
   - Unit tests: `tests/runtime/vfx_host_tests.cpp` (R01 determinism/step-grouping/scrub, R02 multi-view/capture read-only snapshot, R07 pool limits/scene swap/stale handle, Table 8.1 exact counts, inter-emitter RNG isolation).
4. **C ABI v1.16 & C# `Atlantis.Engine` `IVfxView` (`src/runtime/capi/`, `src/csharp/Atlantis.Engine/`):**
   - Bump `ATLANTIS_CAPI_VERSION_MINOR` to `14u`; add C11 types/exports in `atlantis_runtime_capi.h` and `runtime_capi.cpp`.
   - Add `src/csharp/Atlantis.Engine/VfxTypes.cs`; extend `Interfaces.cs`, `GameHost.cs`, `Native/NativeTypes.cs`, `Native/NativeMethods.cs`, `Native/NativeRuntimeBridge.cs`.
   - Tests: `tests/runtime/capi/capi_header_c11_test.c`, `tests/runtime/capi/runtime_capi_tests.cpp`, `tests/csharp/Atlantis.Engine.Tests/Program.cs`.
5. **Co-Authoring Core, CLI, MCP & Avalonia Editor (`src/csharp/`, `src/mcp/`, `src/editor_app/`):**
   - Add `src/csharp/Atlantis.Vfx.Authoring/` and `src/csharp/Atlantis.Vfx.Cli/`; update `src/csharp/CMakeLists.txt` and `tests/csharp/check_csharp_rules.cmake`.
   - Add `src/mcp/Atlantis.Mcp/VfxToolRegistry.cs`; wire `--vfx-session` / `--vfx-dir` in `Program.cs`, `Atlantis.Mcp.csproj`, `src/mcp/CMakeLists.txt`, and refresh `packages.lock.json` (zero new NuGet packages).
   - Add `src/editor_app/Atlantis.Editor.Model/VfxEditor/VfxEditorWorkspaceModel.cs` and `src/editor_app/Atlantis.Editor/VfxEditor/VfxEditorWindow.cs`; wire into `MainWindow.Menus.cs`, `MainWindow.ProjectWorkflow.cs`, `CMakeLists.txt`, and refresh `packages.lock.json`.
6. **GPU, Cross-Language, Editor & MCP Verification:**
   - Add `tests/vulkan_backend/vfx_particle_gpu_tests.cpp` (Fatal VVL=0: single particle, additive-only, smoke+glass interleaving, zero-transparent-mesh visibility, empty zero-draw identity, Forward/Deferred parity, and Impact_Metal A vs B frame PNG checks at ticks 0/10/35/36/54).
   - Add `tests/csharp/Atlantis.Vfx.Tests/` (R01/R05/R06/R07 + C# `.avfx` → C++ binary parity), `src/editor_app/tests/Atlantis.Editor.Tests/VfxEditorTests.cs`, and `src/mcp/tests/Atlantis.Mcp.Tests/VfxMcpTests.cs`.
   - Run all C++, GPU (`VVL=0`), C#, Editor, MCP, package-policy, rule checks, existing image regressions, and Release `--gate --applies` / `--gate --json`.

## Verification Mapping

| Requirement | Verification Target |
|---|---|
| R1 (`.avfx` codec & program) | `atlantis_asset_system_tests` (`vfx_artifact_tests.cpp`), `tests/asset_system/module_boundary_tests.cpp`, C#→C++ binary parity |
| R2 (Shader & interleaved transparent rendering) | `atlantis_vulkan_backend_gpu_tests` (`vfx_particle_gpu_tests.cpp`, Fatal VVL=0), `atlantis_renderer_tests`, existing goldens |
| R3 (CPU evaluator, `VfxHost`, live & capture parity) | `atlantis_runtime_tests` (`vfx_host_tests.cpp`), GPU capture parity tests |
| R4 (C ABI v1.16 & `IVfxView`) | `capi_header_c11_test.c`, `runtime_capi_tests.cpp`, `Atlantis.Engine.Tests` |
| R5 (`Atlantis.Vfx.Authoring`, CLI, MCP, Editor) | `Atlantis.Vfx.Tests`, `Atlantis.Editor.Tests`, `Atlantis.Mcp.Tests`, `check_csharp_rules.cmake`, package policy checks |
| Frame-path zero-regression | `atlantis_runtime --gate --applies` / `--gate --json` on Release |
