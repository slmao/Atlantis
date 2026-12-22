# Plan 0289 — VFX System V1 (F3): Sub-Emitters, Scene Lighting & Fog, Batch Verification & Live Vulkan Preview

- **Status:** Draft
- **Spec:** [Spec 0289](../specs/0289-vfx-v1-f3-subemitters-lighting-fog-and-live-preview.md)
- **ADR:** [ADR 0326](../adr/0326-vfx-subemitters-scene-lighting-fog-and-live-preview.md)
- **Branch:** `feat/0289-vfx-v1-f3-subemitters-lighting-live-preview` (rebased onto `main` `7fa01b95`, C ABI `v1.18`)

## Ordered Task Breakdown

1. **T1 — Governance & Rebase Alignment**
   - Rebase F0/F1+ (`Spec 0287 / ADR 0324`) and F2 (`Spec 0288 / ADR 0325`) onto latest `main` (`7fa01b95`), setting C ABI `v1.18`.
   - Author Spec 0289, Plan 0289, ADR 0326 and register in `docs/specs/README.md`.
2. **T2 — `.avfx` v3 Sub-Emitters, Shading Fields & Official `firework_burst` Asset (`Atlantis::AssetSystem`, `assets/`)**
   - Files: `src/asset_system/include/atlantis/asset_system/vfx_artifact.h`, `src/asset_system/src/vfx_artifact.cpp`, `src/asset_system/src/vfx_source.cpp`, `assets/vfx/firework_burst.vfx.json`, `assets/asset_catalog.txt`, `assets/CMakeLists.txt`.
   - Add `VfxSubEmitterTrigger`, `VfxSubEmitterRule`, `kVfxMaxSubEmittersPerEmitter = 4`, `kVfxMaxSubEmitterDepth = 2`, `triggeredOnly`, `lightingInfluence`, `fogInfluence`, static DAG cycle + depth validation, `.avfx` v3 encode/decode + v1/v2 backward-compatible decode + `encodeVfxArtifactV2`, and `makeFireworkBurstProgram()`.
3. **T3 — VFX Scene Lighting & Height Fog Shaders & Renderer Batching (`shaders/`, `Atlantis::Renderer`)**
   - Files: `shaders/vfx_particle/vfx_particle.slang`, `shaders/vfx_particle_soft/vfx_particle_soft.slang`, `shaders/vfx_ribbon/vfx_ribbon.slang`, `shaders/vfx_ribbon_soft/vfx_ribbon_soft.slang`, `shaders/CMakeLists.txt`, `src/renderer/include/atlantis/renderer/vfx_particles.h`, `src/renderer/src/vfx_particles.cpp`.
   - Expand push constants to 32 B (`lightingInfluence`, `fogInfluence`), update `shaders/CMakeLists.txt` push byte expectations (`32`), include `../deferred_opaque_probe/diffuse_lighting.slang`, implement directional+SH lighting and Premultiplied/Additive height fog, and include lighting/fog in renderer batch keys.
4. **T4 — Sub-Emitter CPU Evaluator, `VfxHost` Propagation & `--vfx-preview` Runtime Mode (`Atlantis::RuntimeHost`, `atlantis_runtime`)**
   - Files: `src/runtime/include/atlantis/runtime/vfx_evaluator.h`, `src/runtime/src/vfx_evaluator.cpp`, `src/runtime/include/atlantis/runtime/vfx_host.h`, `src/runtime/src/vfx_host.cpp`, `src/runtime/cli.h`, `src/runtime/cli.cpp`, `src/runtime/main.cpp`.
   - Implement deterministic `OnBirth`/`OnDeath` sub-emitter queue with `depth <= 2`, velocity/color inheritance, budget saturation (`spawnRejected`), `subEmitterSpawns` telemetry, `lightingInfluence`/`fogInfluence` propagation into `VfxRenderInput`, and executable-private `--vfx-preview` / `--vfx-capture-dir` / `--vfx-ticks` / `--vfx-seed` runner.
5. **T5 — C# Authoring, Simulator, Batch Verifier, CLI & Avalonia Editor (`src/csharp/`, `src/editor_app/`)**
   - Files: `src/csharp/Atlantis.Vfx.Authoring/VfxDocument.cs`, `VfxBinaryCompiler.cs`, `VfxModuleRegistry.cs`, `VfxAuthoringSession.cs`, `VfxCpuSimulator.cs`, `VfxBatchVerifier.cs`, `src/csharp/Atlantis.Vfx.Cli/Program.cs`, `src/editor_app/Atlantis.Editor.Model/VfxEditor/VfxEditorWorkspaceModel.cs`, `src/editor_app/Atlantis.Editor/VfxEditor/VfxEditorWindow.cs`.
   - Sync `.avfx` v3 codec (exact SHA-256 parity with C++), `firework_burst` template, sub-emitter & lighting/fog simulation/editing/validation, `VfxBatchVerifier` + `batch-verify` / `preview-vulkan` CLI commands, and Editor F3 inspector controls + "Live Vulkan Preview" launch helper.
6. **T6 — Tests & Full Debug + Release Verification**
   - Files: `tests/asset_system/vfx_artifact_tests.cpp`, `tests/runtime/vfx_host_tests.cpp`, `tests/vulkan_backend/vfx_particle_gpu_tests.cpp`, `tests/runtime/capi/runtime_capi_tests.cpp`, `tests/csharp/Atlantis.Vfx.Tests/Program.cs`, `src/editor_app/tests/Atlantis.Editor.Tests/VfxEditorTests.cs`.

## Verification Checklist (Mapped to Spec 0289)

- [ ] **R1:** `atlantis_asset_system_tests "[vfx],[asset_catalog],[module_boundary]"` passes (v3 encode/decode, v1/v2 compat, cycle/depth > 2 rejection, `firework_burst.vfx.json` cook/load, Core-only boundary).
- [ ] **R1 Parity:** C++ `atlantis_asset_cooker --kind=vfx` and C# `Atlantis.Vfx.Cli compile --file` produce SHA-256 bit-identical `.avfx` v3 for `impact_metal`, `ribbon_trail`, and `firework_burst`.
- [ ] **R2:** `atlantis_vulkan_backend_gpu_tests "[vfx_particle]"` passes with Fatal `VVL=0` on both Forward & Deferred: directional lighting delta, height fog shift (Premultiplied) & attenuation (Additive), lit/fogged ribbons, soft particles, flipbook blending, glass interleaving.
- [ ] **R2 Zero-Regression:** `atlantis_vulkan_backend_gpu_tests "[water_surface],[projected_decal]"` and `atlantis_image_regression_gpu_tests "[fog],[integrated_showcase],[transparency],[bloom],[cutout]"` pass with zero regressions.
- [ ] **R3:** `atlantis_runtime_tests "[vfx]"` passes (OnDeath/OnBirth sub-emitters, `triggeredOnly`, depth cap `<= 2`, velocity/color inheritance, budget saturation, Drain/Kill, lighting/fog propagation) and C# `vfx-codec-sim` matches C++ counts on `firework_burst`.
- [ ] **R4:** `atlantis_runtime --vfx-preview <firework_burst.avfx> --vfx-capture-dir <tmp> --vfx-ticks 0,18,26,44` writes valid multi-keyframe PNGs + `vfx_preview_report.json` cleanly (`VVL=0`), `Atlantis.Vfx.Cli batch-verify` passes on `assets/vfx/`, and `Atlantis.Editor.Tests` + `Atlantis.Mcp.Tests` pass.
- [ ] **R5:** Release build (`/O2 /W4 /WX /w14062`) and Release `[vfx]` / `[vfx_particle]` tests pass with 0 warnings/errors.
