# Plan 0260 — GPU ROMA and World Probe Single-Bounce Diffuse GI

- **Spec:** [Spec 0260](../specs/0260-gpu-roma-and-world-probe-single-bounce-diffuse-gi.md)
- **ADR:** [ADR 0297](../adr/0297-gpu-roma-world-probe-diffuse-gi-and-deferred-composition.md)
- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2026-12-21
- **Joint Human Review:** Approved (slmao, 2026-12-21; joint approval of Spec 0260 + Plan 0260 + ADR 0297 authorizing implementation)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Implement GPU ROMA-2Z rotation, analytical Cornell surface lookup, double-buffered World Probe single-bounce updates, and mutually-exclusive Deferred fragment composition specified in [Spec 0260](../specs/0260-gpu-roma-and-world-probe-single-bounce-diffuse-gi.md) and [ADR 0297](../adr/0297-gpu-roma-world-probe-diffuse-gi-and-deferred-composition.md), verified end-to-end against [Spec 0257](../specs/0257-cornell-box-analytical-gi-reference-and-roma-geometry-oracle.md) under Fatal VVL.

## Milestones / Task Breakdown

1. **M1 — Shaders & Manifest Registration (R2, R3, R4):**
   - Add `shaders/diffuse_gi/{roma_common.slang,roma_rotate.comp.slang,roma_trace.slang,surface_radiance_cornell.slang,world_probe_update.comp.slang,world_probe_compose.frag.slang}`.
   - Register `diffuse_gi/roma_rotate`, `diffuse_gi/world_probe_update`, `deferred/world_probe_compose`, and `deferred/world_probe_compose_ao` in `shaders/CMakeLists.txt` (`windows_compute` / `windows_deferred` groups; 0 Android impact).
   - Update `tests/shader_system/shader_manifest_tests.cpp` ceilings (`uniqueCompute <= 3`, `uniqueVertex+Fragment <= 209`, `uniqueVertex <= 54`, `android == 56`).
2. **M2 — Renderer `ProbeWorld` Resources, RenderGraph Passes & Mutual Exclusion (R1, R4, R5):**
   - Add `src/renderer/include/atlantis/renderer/diffuse_gi.h` and `src/renderer/src/diffuse_gi.cpp` (`DiffuseGiMode`, GPU-matched struct layouts with `static_assert`, `DeferredProbeWorldGiInput`, `ProbeWorldGiResources` with lazy allocation under `kDeferredGiBudget = 26 MiB` and clean retirement).
   - Extend `RenderPipelineShaderSet` with `ComputeArtifactTable`, `ViewEffectsSettings` with `diffuseGiMode`, and `DeferredFrameInput` with `const DeferredProbeWorldGiInput* probeWorldGi`.
   - Wire mutually-exclusive `roma_rotate` → `world_probe_update` → `world_probe_compose` passes into `Renderer::drawFrame()` and `SceneRenderPipeline` (`Legacy` allocates `0 B`).
   - Add CPU unit tests in `tests/renderer/` verifying `module_boundary_tests`, layout sizes, mode mutual exclusion, and budget accounting.
3. **M3 — Runtime CLI & Compute Manifest Plumbing (R1):**
   - Populate `RenderPipelineShaderSet::computeArtifacts` from `ShaderManifest::computeEntries` in `src/runtime/src/bootstrap_config.cpp`.
   - Add `--diffuse-gi legacy|probe-world` to `src/runtime/cli.{h,cpp}`, `bootstrap_config.{h,cpp}`, and `runtime_application.cpp` + CLI unit tests in `tests/runtime/cli_tests.cpp`.
4. **M4 — Fatal-VVL GPU Parity, Cornell Quantitative Verification & Full Gates (R1–R5):**
   - Add `tests/vulkan_backend/roma_world_probe_gpu_tests.cpp` (linking `atlantis_cornell_gi_oracle`) verifying:
     1. Bit-exact GPU vs. CPU ROMA-2Z parity across all 16 axes (`64³` and `128³`);
     2. Constant-field (`< 1%` FP16) & black-field (`0.0`, `0` NaN/Inf) GPU invariants;
     3. End-to-end Cornell Deferred `CamFront` & `CamOffscreenRed` (off-screen red bleed, view stability, light-off & 2× light-step response, quantitative GI-only comparison against Spec 0257 `1,024 spp` reference);
     4. Mode switch (`Legacy ↔ ProbeWorld`), resize, `26 MiB` budget enforcement, and clean teardown under Fatal VVL.
   - Run Windows Debug/Release builds, Android `arm64-v8a` build, CPU/GPU suites, `tests/image_regression`, and performance check.

## Files / Modules Touched (expected)

| File / Module | Change | Maps to |
|---|---|---|
| `shaders/diffuse_gi/{roma_common,roma_trace,surface_radiance_cornell}.slang`, `shaders/diffuse_gi/{roma_rotate.comp,world_probe_update.comp,world_probe_compose.frag}.slang` | GPU ROMA-2Z rotation, word-masked trace, analytical Cornell surface lookup, World Probe 6×6/8×8 update, Deferred fragment composition | R2, R3, R4 |
| `shaders/CMakeLists.txt`, `tests/shader_system/shader_manifest_tests.cpp` | Register 2 compute + 2 Deferred fragment shaders; update manifest ceilings (`uniqueCompute <= 3`, `uniqueVertex+Fragment <= 209`) | R1–R4 |
| `src/renderer/include/atlantis/renderer/{diffuse_gi.h,deferred_frame.h,scene_render_pipeline.h}`, `src/renderer/src/{diffuse_gi.cpp,renderer.cpp,scene_render_pipeline.cpp}`, `src/renderer/CMakeLists.txt` | `DiffuseGiMode`, `ComputeArtifactTable`, `ProbeWorldGiResources` (under 26 MiB), mutually-exclusive RenderGraph compute + compose passes | R1, R4, R5 |
| `src/runtime/{cli.h,cli.cpp}`, `src/runtime/include/atlantis/runtime/bootstrap_config.h`, `src/runtime/src/{bootstrap_config.cpp,runtime_application.cpp}` | Populate `computeArtifacts` from manifest; wire `--diffuse-gi legacy|probe-world` | R1 |
| `tests/renderer/{diffuse_gi_tests.cpp,CMakeLists.txt}`, `tests/runtime/cli_tests.cpp`, `tests/vulkan_backend/{roma_world_probe_gpu_tests.cpp,CMakeLists.txt}` | Unit tests, CLI tests, Fatal-VVL GPU ROMA bit-parity & Cornell World Probe GI verification | R1–R5 |

## Sequencing & Dependencies

`M1 (Shaders & Manifest)` → `M2 (Renderer & RenderGraph)` & `M3 (Runtime CLI/Manifest)` → `M4 (Fatal-VVL GPU Parity & Full Gates)`. Builds directly on merged [Spec 0256](../specs/0256-compute-pipeline-device-local-ssbo-and-rendergraph-buffer-sync.md) and [Spec 0257](../specs/0257-cornell-box-analytical-gi-reference-and-roma-geometry-oracle.md).

## Verification Checklist

- [ ] `R1`: `Legacy` mode allocates `0 B` of ROMA/World resources; `ProbeWorld` suppresses legacy SSGI; CLI `--diffuse-gi` parses cleanly; `module_boundary_tests` passes.
- [ ] `R2`: `roma_world_probe_gpu_tests` proves 100% bit-identical GPU vs. CPU ROMA-2Z columns across all 16 axes (`64³` and `128³`) under Fatal VVL.
- [ ] `R3`: GPU constant-radiance $L_0$ error `< 1%` (FP16), black-field literal `0.0` (`0` NaN/Inf); `world_probe_update` writes finite `6×6` irradiance and `8×8` distance moments across ping-pong `DeviceLocal` SSBOs.
- [ ] `R4`: End-to-end Cornell `CamOffscreenRed` shows strong red bleed on the tall white box with `redWallPixels == 0`; `CamFront` vs. `CamOffscreenRed` color delta `< 5%`; light-off reaches `0`, 2× light scales linearly; linear GI-only metrics match Spec 0257 within expected World-probe bounds.
- [ ] `R5`: Total `ProbeWorld` allocation stays inside `kDeferredGiBudget = 26 MiB` (`BudgetExceeded` falls back cleanly); Windows Debug/Release + Android `arm64-v8a` build clean; `tests/vulkan_backend -L gpu`, `tests/runtime -L gpu`, and `tests/image_regression` (`163/163`, `0` pixel diffs) pass under Fatal VVL.

## Rollback Plan

Revert the PR commit(s): `DiffuseGiMode::Legacy` is the default, all new shaders/resources are strictly additive (`windows_compute` / `windows_deferred`), and no existing asset, schema, or golden is modified.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). Deltas: none — all unit, Fatal-VVL GPU, Android cross-compile, image regression, and `--gate` checks apply.
