# Plan 0197 — Shader Variant Governance, Specialization Constants, Stage Deduplication, and Declarative Shader Manifest

- **Spec:** [Spec 0197](../specs/0197-shader-variant-governance-and-manifest.md)
- **Status:** Draft
- **Author:** Antigravity, at the maintainer's direction (2026-12-14)
- **Joint Human Review:** pending

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).
Describe ordered changes, file scope, and verification. Keep complete source
files, function implementations, candidate diffs, and exhaustive test inventories
in code/PRs; use small pseudocode or normative layouts only to resolve ambiguity.
Link Spec requirements and ADR decisions instead of restating them.

## Objective

Implement [Spec 0197](../specs/0197-shader-variant-governance-and-manifest.md) R1–R5 and [ADR 0238](../adr/0238-shader-variant-governance-specialization-constants-and-manifest.md) D1–D4 across five reviewable, independently verifiable milestones: add core Vulkan 1.0 / SPIR-V 1.0 specialization constants to RHI, Vulkan Backend, and Shader System; add `ShaderManifest`, `-D` defines, fragment-only compilation, and data-driven contracts to Shader System and `atlantis_shader_compiler`; consolidate layout-invariant shaders onto specialization constants and replace scattered CMake/wrapper plumbing with one declarative `shaders/CMakeLists.txt` emitting `shader_manifest.json`; migrate `SceneRenderPipeline`, `RuntimeApplication`, `main.cpp`, `frame_capture.cpp`, `deferred_opaque_probe.cpp`, and Android (`android_main.cpp`, `android/app/build.gradle`) onto manifest-driven discovery; and run full build, Fatal-VVL GPU, golden-image, boundary, portability, and paired Bistro performance verification.

## Joint Review Decisions (J1–J5)

- **J1 — Core Vulkan 1.0 / SPIR-V 1.0 Specialization Constants (R1, ADR 0238 D1):** Add `rhi::SpecializationConstant` + stage spans on `PipelineCreateParams`, wire `VkSpecializationInfo` in `VulkanDevice::createPipeline()` (failing cleanly on duplicate `constantId`), and add backwards-compatible `specializationConstants` reflection in `Atlantis::ShaderSystem`.
- **J2 — Layout-Invariant Consolidation Only in Phase 1 (R2, ADR 0238 D1):** Collapse `without_specular_*` (46 pairs / 92 `.spv`), `output_transform` unorm/srgb/shadow_grade/look_lut (16 → 6 `.spv`), and `deferred_copy` (2 `.spv`) via specialization constants, and delete the 5 dead diagnostic `ssgi_*` pairs (10 `.spv`). Keep descriptor-varying / vertex-varying / MRT-varying variants explicit to preserve exact `0` delta on Bistro `descriptor_writes`.
- **J3 — Stage-Decoupled Fragment Compilation, Native `-D` Defines, and Data-Driven Compiler Contracts (R3, ADR 0238 D2):** Extend `atlantis_shader_compiler` with `--define`, `--vertex-reflection` (fragment-only mode with full cross-stage varying validation), and explicit contract flags; remove hidden recursive regexes from `src/shader_system/CMakeLists.txt`; retire all 153 generated wrapper `.slang` files and all 12 checked-in `#define / #include` wrapper `.slang` files.
- **J4 — One Declarative `shaders/CMakeLists.txt` & Portable `shader_manifest.json` (R4, R5, ADR 0238 D3/D4):** Replace the 30 micro `shaders/*/CMakeLists.txt` files and `src/runtime/deferred_frame_shaders.cmake` with one declarative registry emitting `${CMAKE_BINARY_DIR}/shaders/shader_manifest.json` (`schemaVersion: 1`, relative paths only) and aggregate targets `atlantis_all_shaders` / `atlantis_runtime_shaders`. Load `ShaderManifest` in `RuntimeApplication` and `android_main.cpp`, package `"android"` entries dynamically in `android/app/build.gradle`, and pass a plain `ShaderSystem`-free `ShaderArtifactTable` into `SceneRenderPipeline` (preserving `Renderer`'s `Core + RHI + RenderGraph` link closure).
- **J5 — Compatibility, Zero Golden Re-Capture, and Paired Bistro Performance Gate:** Retain legacy `BootstrapConfig` per-path fields and legacy `ATLANTIS_<name>_SHADER_OUTPUT_DIR` exports so ~27 existing image-regression/Vulkan/example callers stay green without churn; verify 100% Fatal-VVL GPU + image-regression parity with zero golden re-capture and passing paired Release Bistro `--gate --json`.

## Milestones / Task Breakdown

1. **M0 — Joint Design Review.** Review Spec 0197, ADR 0238, and Plan 0197 together and resolve J1–J5 in one decision. Implementation begins from `main` after the maintainer accepts ADR 0238 and merges the design PR.

2. **M1 — Specialization Constants in `Atlantis RHI`, `Atlantis Vulkan Backend`, and `Atlantis Shader System` (R1; ADR 0238 D1).**
   - Add `rhi::SpecializationConstant` (`constantId`, `value`) and defaulted `vertexSpecializationConstants` / `fragmentSpecializationConstants` spans to `PipelineCreateParams` in `src/rhi/include/atlantis/rhi/types.h` (keeping `debugName` last).
   - Wire `VkSpecializationInfo` / `VkSpecializationMapEntry` in `VulkanDevice::createPipeline()` (`src/vulkan_backend/src/vulkan_device.cpp`), rejecting duplicate `constantId` per stage with `PipelineCreateError::PipelineCreationFailed`.
   - Extend `ReflectionMetadata` (`src/shader_system/include/atlantis/shader_system/reflection_metadata.h`, `reflection_metadata.cpp`, `reflection_loader.cpp`, `slang_json_transform.cpp`) with optional `specializationConstants` (`SpecializationConstantReflection{constantId, name, type}`), parsed from Slang's `"kind": "specializationConstant"` entries and backwards-compatible with v1 reflection JSON.
   - Add GPU unit tests in `tests/vulkan_backend/` (specialization constant value dispatch under Fatal VVL + duplicate `constantId` rejection) and CPU unit tests in `tests/shader_system/` (transform + save/load round-trip + v1 compatibility).

3. **M2 — `ShaderManifest`, Native `-D` Defines, Fragment-Only Mode, and Data-Driven Contracts (`ShaderSystem` & `atlantis_shader_compiler`) (R3, R4; ADR 0238 D2/D3).**
   - Add `defines` to `SlangCompileRequest` / `buildSlangcArgv()` (`src/shader_system/include/atlantis/shader_system/command_line.h`, `src/shader_system/src/command_line.cpp`) and unit tests in `tests/shader_system/command_line_tests.cpp`.
   - Add `<atlantis/shader_system/shader_manifest.h>` and `src/shader_system/src/shader_manifest.cpp` (`ShaderManifest`, `ShaderManifestEntry`, `ShaderManifestLoadError`, `loadShaderManifest()`), plus unit tests in `tests/shader_system/shader_manifest_tests.cpp` (valid load, relative path resolution, group filtering, duplicate ID rejection, absolute/`..` path traversal rejection, unsupported schema version).
   - Extend `atlantis_shader_compiler` (`src/tools/shader_compiler/main.cpp`, `compile_and_validate.h`, `compile_and_validate.cpp`) with:
     - repeatable `--define=<NAME[=VALUE]>`,
     - fragment-only mode via `--vertex-reflection=<path>` (compiles/validates fragment only, cross-checks varying inputs against loaded base vertex reflection JSON, publishes `.frag.spv`, `.frag.refl.json`, `.stamp`),
     - explicit data-driven contract flags (`--uniform-stages`, `--sampler-count`, `--vertex-push-bytes`, `--fragment-push-bytes`, `--spec-constant`) alongside legacy `--expected-contract`.
   - Remove `specularDiagnosticBaseContract()` once M3 migrates `without_specular_*`; add compiler CLI tests in `tests/tools/shader_compiler/toolchain_integration_tests.cpp`.

4. **M3 — Shader Consolidation & Declarative `shaders/CMakeLists.txt` Registry Emitting `shader_manifest.json` (R2, R3, R4; ADR 0238 D1/D2/D3).**
   - Update shaders for specialization-constant consolidation:
     - `shaders/pbr_ibl/pbr_ibl.slang` & `shaders/pbr_ibl_normal_map/pbr_ibl_normal_map.slang`: replace `#ifdef ATLANTIS_OMIT_TARGET_ENVIRONMENT_SPECULAR` with `[[vk::constant_id(0)]] const bool kOmitEnvironmentSpecular = false;`.
     - Create unified `shaders/output_transform/output_transform.slang` (`[[vk::constant_id(0)]] const bool kEncodeSrgb`, `[[vk::constant_id(1)]] const bool kApplyShadowGrade`) replacing `shaders/output_transform_unorm/output_transform_unorm.slang` and `shaders/output_transform_srgb/output_transform_srgb.slang`.
     - `shaders/temporal_antialiasing/taa_composite.slang`: replace `#if defined(ATLANTIS_DEFERRED_COPY)` with `[[vk::constant_id(0)]] const bool kExactTexelLoad = false;`.
   - Delete obsolete checked-in wrapper `.slang` files:
     - `shaders/metallic_environment_diagnostic/without_specular_pbr_ibl*.slang` (6 files),
     - `shaders/pbr_ibl/pbr_ibl_occlusion*.slang` (2 files), `shaders/pbr_ibl_normal_map/pbr_ibl_normal_map_occlusion*.slang` (2 files),
     - `shaders/pbr_direct_lit/pbr_direct_lit_metallic_roughness.slang` & `shaders/pbr_direct_lit_normal_map/pbr_direct_lit_normal_map_metallic_roughness.slang` (2 files).
   - Remove hidden recursive regex expansion from `atlantis_add_slang_shader_pair()` in `src/shader_system/CMakeLists.txt` and add pure `atlantis_add_slang_fragment_variant()`.
   - Create declarative `shaders/CMakeLists.txt` (declaring all base pairs, fragment-only variants, `-D` defines, explicit contracts, package groups, legacy `ATLANTIS_<name>_SHADER_OUTPUT_DIR` exports, `atlantis_all_shaders`, `atlantis_runtime_shaders`, and generating `${CMAKE_BINARY_DIR}/shaders/shader_manifest.json`).
   - Replace the 30 `add_subdirectory(shaders/...)` calls in root `CMakeLists.txt` with one `add_subdirectory(shaders)`, remove the 30 micro `shaders/*/CMakeLists.txt` files and `src/runtime/deferred_frame_shaders.cmake`.
   - Add manifest completeness & artifact-count audit test in `tests/shader_system/shader_manifest_tests.cpp` (asserting 100% file existence, exact unique vertex count, zero dead diagnostic SSGI / `without_specular_*` files, and zero generated wrapper `.slang` files).

5. **M4 — Migrate `Atlantis Renderer`, `Atlantis Runtime`, Android, and Affected Tests onto Manifest & Specialization Constants (R2, R5; ADR 0238 D1/D4).**
   - **`Atlantis Renderer` (`src/renderer/`):**
     - Add `ShaderArtifactPaths` and `ShaderArtifactTable` (`std::unordered_map<std::string, ShaderArtifactPaths>`) on `RenderPipelineShaderSet` (`scene_render_pipeline.h`).
     - Update `Renderer::drawFrame()` (`renderer.cpp`) so `lookLut` always pushes the uniform 20-byte struct (with zeroed grade fields when `!shadowGrade`).
     - Update `scene_render_pipeline.cpp`, `view_effects.cpp`, and `deferred_frame.cpp` to resolve every lazy/effect/Deferred/output-transform shader through `ShaderArtifactTable` (zero `parent_path()` directory traversal), pass `kOmitEnvironmentSpecular` for `omitEnvironmentSpecular`, `kEncodeSrgb` / `kApplyShadowGrade` for `output_transform_shadow_grade` / `output_transform_look_lut`, and `kExactTexelLoad` for Deferred blend copy.
   - **`Atlantis Runtime` (`src/runtime/`):**
     - Add `std::string shaderManifestPath;` to `BootstrapConfig` (`bootstrap_config.h`, `bootstrap_config.cpp`).
     - Update `src/runtime/CMakeLists.txt`: replace 27 `ATLANTIS_RUNTIME_*_SHADER_DIR` definitions and 50+ `*_shaders` deps with `ATLANTIS_RUNTIME_SHADER_MANIFEST_PATH` and `atlantis_runtime_shaders`.
     - Simplify `src/runtime/main.cpp` to populate `config.shaderManifestPath` (deleting ~180 lines of manual shader path assembly).
     - Update `RuntimeApplication::initializeSteps()` (`runtime_application.cpp`) to load `ShaderManifest` when `config.shaderManifestPath` is non-empty and populate `RenderPipelineShaderSet` + `ShaderArtifactTable` (retaining legacy per-path fallback for manual `BootstrapConfig` unit/GPU tests).
     - Update `frame_capture.cpp` (use `ShaderArtifactTable` + `kOmitEnvironmentSpecular` spec constant instead of `without_specular_*.frag.spv`) and `deferred_opaque_probe.cpp` (resolve via manifest/shared vertex).
   - **Android (`android/app/build.gradle`, `src/runtime/android/`):**
     - Replace the ~115-line duplicated `namedAssetRelativePaths` shader list in `android/app/build.gradle` with dynamic JSON parsing of `${atlantisBuildDir}/shaders/shader_manifest.json` for `"android"`-group entries.
     - Add `extractShaderManifest()` in `src/runtime/android/asset_extraction.h` / `asset_extraction.cpp` and simplify `src/runtime/android/android_main.cpp` to extract the manifest closure and set `config.shaderManifestPath`.
   - **Affected Tests:**
     - Update `tests/shader_system/output_transform_reflection_cross_check_tests.cpp` for unified `output_transform` + specialization constants.
     - Update `tests/image_regression/lighting_demo_gpu_tests.cpp` (`shadow_grade` & `look_lut` sections) and `tests/image_regression/shadow_gpu_tests.cpp` (`local_shadow` & `planar_reflection` shared base vertex loading).
     - Update `tests/runtime/runtime_smoke_gpu_tests.cpp` (`checkGiPipelineFallback` removing `"deferred/ssgi_*"` from `shaders().artifacts`) and `tests/renderer/scene_render_pipeline_tests.cpp` (logical-ID contract + manifest completeness check).

6. **M5 — Documentation Sync & Final End-to-End Verification (R1–R5; J5).**
   - Update `shaders/README.md` (currently still references retired pre-Spec-0008 GLSL), `docs/architecture/module_boundaries.md` (`Atlantis Shader System` and `Atlantis Renderer` sections), and `docs/specs/README.md`.
   - Execute every item in the Verification Checklist below (clean build artifact count audit, unit tests, boundary tests, Fatal-VVL GPU suites, golden-image suites, `atlantis_deferred_opaque_probe`, `editor_app` CTest, non-Deferred / Android portability check, and paired Release Bistro `--gate --json`).

## Files / Modules Touched (expected)

### `src/rhi/` & `src/vulkan_backend/`
- `src/rhi/include/atlantis/rhi/types.h` (modified — `SpecializationConstant` + `PipelineCreateParams` spans)
- `src/vulkan_backend/src/vulkan_device.cpp` (modified — `VkSpecializationInfo` wiring & duplicate-ID guard)

### `src/shader_system/` & `src/tools/shader_compiler/`
- `src/shader_system/CMakeLists.txt` (modified — add `shader_manifest.cpp`, remove recursive regexes, add `atlantis_add_slang_fragment_variant()`)
- `src/shader_system/include/atlantis/shader_system/command_line.h` & `src/shader_system/src/command_line.cpp` (modified — `defines` → `-D`)
- `src/shader_system/include/atlantis/shader_system/reflection_metadata.h` & `src/shader_system/src/reflection_metadata.cpp` (modified — `SpecializationConstantReflection`)
- `src/shader_system/src/reflection_loader.cpp` & `src/shader_system/src/slang_json_transform.cpp` (modified — parse/serialize specialization constants)
- `src/shader_system/include/atlantis/shader_system/shader_manifest.h` & `src/shader_system/src/shader_manifest.cpp` (new)
- `src/tools/shader_compiler/main.cpp`, `compile_and_validate.h`, `compile_and_validate.cpp` (modified — `--define`, `--vertex-reflection`, data-driven contracts; remove `specularDiagnosticBaseContract()`)

### `shaders/` & root `CMakeLists.txt`
- `CMakeLists.txt` (modified — replace 30 `add_subdirectory(shaders/...)` calls with `add_subdirectory(shaders)`)
- `shaders/CMakeLists.txt` (new — single declarative shader registry & `shader_manifest.json` generator)
- `shaders/README.md` (modified)
- `shaders/output_transform/output_transform.slang` (new — replaces `shaders/output_transform_unorm/output_transform_unorm.slang` and `shaders/output_transform_srgb/output_transform_srgb.slang`)
- `shaders/pbr_ibl/pbr_ibl.slang`, `shaders/pbr_ibl_normal_map/pbr_ibl_normal_map.slang` (modified — `kOmitEnvironmentSpecular` spec constant)
- `shaders/temporal_antialiasing/taa_composite.slang` (modified — `kExactTexelLoad` spec constant)
- Deleted: 30 micro `shaders/*/CMakeLists.txt` files, `shaders/output_transform_{unorm,srgb}/output_transform_{unorm,srgb}.slang`, and 12 checked-in `#define / #include` wrapper `.slang` files (`without_specular_pbr_ibl*.slang`, `pbr_ibl*_occlusion*.slang`, `pbr_direct_lit*_metallic_roughness.slang`).

### `src/renderer/` (strictly `Core + RHI + RenderGraph` only)
- `src/renderer/include/atlantis/renderer/scene_render_pipeline.h` (modified — `ShaderArtifactPaths`, `ShaderArtifactTable`)
- `src/renderer/src/renderer.cpp` (modified — uniform 20B `lookLut` push constant)
- `src/renderer/src/scene_render_pipeline.cpp`, `src/renderer/src/view_effects.cpp`, `src/renderer/src/deferred_frame.cpp` (modified — manifest logical-ID lookup + specialization constants)

### `src/runtime/` & `android/`
- `src/runtime/CMakeLists.txt` (modified — single `ATLANTIS_RUNTIME_SHADER_MANIFEST_PATH` & `atlantis_runtime_shaders`, remove `include(deferred_frame_shaders.cmake)`)
- `src/runtime/deferred_frame_shaders.cmake` (deleted)
- `src/runtime/include/atlantis/runtime/bootstrap_config.h`, `src/runtime/src/bootstrap_config.cpp` (modified — `shaderManifestPath`)
- `src/runtime/main.cpp`, `src/runtime/src/runtime_application.cpp`, `src/runtime/src/frame_capture.cpp`, `src/runtime/src/deferred_opaque_probe.cpp` (modified)
- `src/runtime/android/asset_extraction.h`, `src/runtime/android/asset_extraction.cpp`, `src/runtime/android/android_main.cpp`, `android/app/build.gradle` (modified — manifest-driven packaging & extraction)

### `tests/` & `docs/`
- `tests/shader_system/CMakeLists.txt`, `command_line_tests.cpp`, `reflection_metadata_tests.cpp`, `slang_json_transform_tests.cpp`, `output_transform_reflection_cross_check_tests.cpp`, `shader_manifest_tests.cpp` (new)
- `tests/tools/shader_compiler/toolchain_integration_tests.cpp` (modified)
- `tests/vulkan_backend/` specialization-constant GPU tests (modified/new)
- `tests/renderer/scene_render_pipeline_tests.cpp` (modified)
- `tests/runtime/bootstrap_config_tests.cpp`, `tests/runtime/runtime_smoke_gpu_tests.cpp` (modified)
- `tests/image_regression/lighting_demo_gpu_tests.cpp`, `tests/image_regression/shadow_gpu_tests.cpp` (modified)
- `docs/architecture/module_boundaries.md`, `docs/specs/README.md` (modified at M5)

## Sequencing & Dependencies

- **M1 before M3/M4:** Specialization constants must exist in RHI, Vulkan Backend, and Shader System reflection before shaders and `SceneRenderPipeline` adopt `[[vk::constant_id(N)]]`.
- **M2 before M3:** `shaders/CMakeLists.txt` relies on `atlantis_shader_compiler`'s `--define`, `--vertex-reflection`, and data-driven contract flags, and emits `shader_manifest.json` matching `ShaderManifest`'s schema.
- **M3 before M4:** Runtime, Renderer, and Android consume the logical IDs and `shader_manifest.json` produced by `shaders/CMakeLists.txt`.
- **Independent of Spec 0195:** Spec 0195 edits only Deferred SSGI trace-reach shader math in `shaders/screen_space_diffuse_gi/`; if 0195 lands concurrently, `shaders/CMakeLists.txt` tracks the exact same source files with zero conflict.

## Verification Checklist

- [ ] **Artifact & build reduction audit (R2, R3, R4):** Fresh build of `atlantis_all_shaders` produces `<= 190` total `.spv` files (`<= 40` `.vert.spv`), `0` files under `build/generated/shaders/`, `0` `without_specular_*` artifacts, and `0` dead `ssgi_*diagnostic*` artifacts, with every `.spv` passing `spirv-val --target-env vulkan1.0`.
- [ ] **Shader System & Compiler unit tests (R1, R3, R4):** `atlantis_shader_system_tests` and `atlantis_shader_compiler_tests` pass 100% (including `shader_manifest_tests.cpp` manifest completeness check, `-D` defines, `--vertex-reflection` cross-stage validation, and specialization-constant reflection).
- [ ] **RHI & Vulkan Backend specialization-constant GPU tests (R1):** `atlantis_vulkan_backend_gpu_tests` passes 100% under Fatal VVL, proving distinct specialization values change shader behavior on one SPIR-V binary and duplicate `constantId` fails cleanly.
- [ ] **Renderer boundary & unit tests (R4, R5):** `atlantis_renderer_tests` (`[boundary]` and `scene_render_pipeline_tests.cpp`) passes 100%, confirming zero `ShaderSystem` includes in `src/renderer/`.
- [ ] **Runtime unit & GPU tests under Fatal VVL (R2, R5):** `atlantis_runtime_tests` and `ctest -L gpu` (`tests/runtime`) pass 100% under Fatal VVL (including metallic environment diagnostic `kOmitEnvironmentSpecular`, Deferred blend copy `kExactTexelLoad`, Deferred GI fallback, Forward/Deferred AO/TAA/SSGI/DoF/Planar, and dynamic catalog loading).
- [ ] **Image regression tests (R2, R5):** `atlantis_image_regression_tests` and `atlantis_image_regression_gpu_tests` pass 100% with **zero golden re-capture**.
- [ ] **Opt-in opaque probe & Editor integration tests (R5):** `atlantis_deferred_opaque_probe` compiles cleanly and `ctest -L editor_app` passes 100% under Fatal VVL.
- [ ] **Portability check (Non-functional — Portability):** Non-Deferred compilation check of `atlantis_renderer` and `atlantis_runtime_host` passes `/W4 /WX`, and `"android"` manifest group closure check verifies all required Android shaders and Gradle manifest parsing.
- [ ] **Paired Release Bistro performance gate (Non-functional — Performance):** Release `build-prof` paired `atlantis_runtime --gate --json` passes (`verdict: "pass"`, `exit_code: 0`) with exact `0` delta across all 13 gated counters (`descriptor_writes`, `descriptor_set_binds`, `pipeline_binds`, `draw_calls`, etc.).

## Rollback Plan

Reverting the implementation PR commit(s) cleanly restores the prior per-directory `shaders/*/CMakeLists.txt` files, `src/runtime/deferred_frame_shaders.cmake`, recursive `atlantis_add_slang_shader_pair()`, checked-in wrapper `.slang` files, and `BootstrapConfig` path wiring with zero persistent asset, catalog, or golden-image format changes (`shader_manifest.json` is a non-committed build-tree artifact).

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). Deltas specific to this plan:
- Fresh build-tree `.spv` count and subprocess reduction measurements must be reported in the implementation PR description.
- Paired Release Bistro `--gate --json` verdict and counter deltas must be recorded in the implementation PR description (applies because `src/rhi/`, `src/vulkan_backend/`, `src/renderer/`, `src/runtime/`, and `shaders/` are modified).
