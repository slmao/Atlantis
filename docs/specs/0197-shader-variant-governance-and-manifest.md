# Spec 0197 — Shader Variant Governance, Specialization Constants, Stage Deduplication, and Declarative Shader Manifest

- **Status:** Draft
- **Author:** Antigravity, at the maintainer's direction (2026-12-14)
- **Created:** 2026-12-14
- **Related Plan(s):** [Plan 0197](../plans/0197-shader-variant-governance-and-manifest.md)
- **Approval:** pending
- **Related ADR(s):** [ADR 0238](../adr/0238-shader-variant-governance-specialization-constants-and-manifest.md) (`Proposed`)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).
State each requirement once; link ADR rationale and map verification to the
requirements rather than adding duplicate acceptance or review-decision lists.
Keep implementation code, diffs, review transcripts, and execution logs in PRs.

## Summary

Bring Atlantis's shader compilation, variant governance, and artifact discovery under a single declarative architecture without raising the Vulkan 1.0 / SPIR-V 1.0 floor ([ADR-0028](../adr/0028-shader-system-source-language-and-compiler.md)), widening any module boundary, or adding runtime descriptor writes:

1. **Core Vulkan 1.0 / SPIR-V 1.0 Specialization Constants:** Extend `Atlantis RHI`, `Atlantis Vulkan Backend`, and `Atlantis Shader System` reflection with 32-bit scalar specialization constants (`[[vk::constant_id(N)]]`), and collapse every layout-invariant `#ifdef` permutation axis onto specialization constants (`without_specular`, output-transform sRGB/unorm & shadow-grade/LUT switches, and `deferred_copy` vs `taa_composite`).
2. **Stage-Decoupled Compilation & Native `-D` Defines:** Extend `atlantis_shader_compiler` with `--define=NAME=VALUE`, data-driven contract validation flags, and fragment-only variant compilation cross-checked against its shared base vertex reflection JSON — eliminating redundant vertex compiles, all 153 CMake-generated wrapper `.slang` files, and all 12 single-line checked-in `#define / #include` wrapper `.slang` files.
3. **Declarative Single-Source Shader Registry & `shader_manifest.json`:** Replace hidden recursive regex expansion in `src/shader_system/CMakeLists.txt`, 30 scattered `shaders/*/CMakeLists.txt` boilerplate files, `src/runtime/deferred_frame_shaders.cmake`, 27 `ATLANTIS_RUNTIME_*_SHADER_DIR` compile definitions, 50+ manually listed `*_shaders` target dependencies, and three hand-synchronized shader path tables (`main.cpp`, `android_main.cpp`, `android/app/build.gradle`) with one declarative `shaders/CMakeLists.txt` registry emitting a portable `${CMAKE_BINARY_DIR}/shaders/shader_manifest.json` loaded by `Atlantis Shader System` and projected into `Atlantis Renderer` as a plain `ShaderSystem`-free artifact table.

## Motivation / Problem Statement

Measured on `origin/main` (`c5803856`), Atlantis's shader build and wiring have outgrown the original single-pair Phase 1 scaffolding ([Spec 0008](0008-shader-system-foundation.md)):

1. **Combinatorial artifact bloat and redundant compilation.** The Windows build compiles **205 shader pairs = 410 `.spv` files** and **410 `.refl.json` files** (**820 `slangc` + `spirv-val` subprocesses**):
   - **169 of 205 `.vert.spv` files are byte-identical duplicates** (SHA-256 deduplication shows only **36** unique vertex binaries; `pbr_ibl.vert.spv` is compiled **48 times** and `pbr_ibl_normal_map.vert.spv` **44 times**) because `atlantis_add_slang_shader_pair()` unconditionally compiles both stages for every fragment-only variant.
   - **46 shader pairs (92 `.spv`, 22.4% of all shaders)** exist solely for one diagnostic boolean (`ATLANTIS_OMIT_TARGET_ENVIRONMENT_SPECULAR`, `without_specular_*`) that already uses the exact production descriptor set layout.
   - **5 shader pairs (10 `.spv`) are completely dead/unreachable** (`ssgi_base_color_diagnostic`, `ssgi_glass_opacity_diagnostic`, `ssgi_metallic_map`, `ssgi_normal_roughness_roughness_map`, `ssgi_normal_roughness_shading_normal_map`), silently emitted because `src/shader_system/CMakeLists.txt` lines 114–126 recursively match `EXPECTED_CONTRACT == textured-material` with a wildcard regex.
   - **8 output-transform pairs (16 `.spv`)** duplicate tone-mapping source across `output_transform_unorm.slang` and `output_transform_srgb.slang` and compile 6 redundant vertex + fragment combinations for `shadow_grade` and `look_lut`.
   - **153 generated wrapper `.slang` files** (`build/generated/shaders/*.slang`) and **12 checked-in 2–3 line `#define / #include` `.slang` wrappers** exist only because `atlantis_shader_compiler` does not forward `-D NAME=VALUE` to `slangc`.
2. **Hidden recursive CMake variant expansion.** `src/shader_system/CMakeLists.txt` (lines 100–183) embeds 5 recursive `if(ARG_EXPECTED_CONTRACT MATCHES ...)` cascades that silently spawn variants across 4 output directories and 5 global CMake properties. Adding one shader contract requires inspecting hidden regexes to avoid unintended cross-products.
3. **9-file hand-synchronized shader plumbing across 4 languages/build systems.** Adding a shader pass or variant today requires manually editing: `shaders/<dir>/CMakeLists.txt`, root `CMakeLists.txt` (30 `add_subdirectory()` lines), `src/shader_system/src/descriptor_contract.cpp`, `src/tools/shader_compiler/compile_and_validate.cpp` (300+ lines of prefix-parsing `if/else if`), `src/runtime/CMakeLists.txt` (27 `ATLANTIS_RUNTIME_*_SHADER_DIR` macros + 50+ target deps), `bootstrap_config.h` (92 shader-path fields), `src/runtime/main.cpp` (180+ lines), `src/runtime/android/android_main.cpp` (210+ lines), and `android/app/build.gradle` (115+ lines). Inside `src/renderer/`, lazy effect/Deferred/SSGI/AO/planar loading relies on fragile `localShadowShaderDirectory.parent_path() / ...` string concatenation with no build-time completeness check.

## Goals

- Cut compiled `.spv` artifacts by **>50%** (**410 → 186 `.spv`**, `-54.6%`) and vertex shader compilations by **>80%** (**205 → 37 `.vert.spv`**, `-82.0%`), eliminating **448** `slangc`/`spirv-val` subprocesses, all **153** generated wrapper `.slang` files, all **12** checked-in `#define / #include` wrapper `.slang` files, and all **5** dead diagnostic SSGI shader pairs.
- Add first-class, backend-agnostic Vulkan 1.0 / SPIR-V 1.0 specialization constant support to `Atlantis RHI`, `Atlantis Vulkan Backend`, and `Atlantis Shader System` reflection.
- Establish **one declarative shader registry** (`shaders/CMakeLists.txt`) emitting one portable, configuration-independent **`shader_manifest.json`**, replacing scattered shader macros, target lists, Android relative-path lists, and Renderer `parent_path()` traversal.
- Preserve **100% of existing module boundaries** (`ShaderSystem` = `Core` only; `Renderer` = `Core + RHI + RenderGraph` only; `Tools` = sole subprocess launcher), **zero extra descriptor bindings/writes** on the hot path, **zero golden-image changes**, and **zero Bistro performance regression**.

## Non-Goals

- Consolidating *descriptor-varying* or *vertex-input-varying* or *MRT-count-varying* material permutations (`normal_map`, `metallic_roughness`, `occlusion`, `local_shadow`, `screen_ao`, `planar_reflection`, Forward 3-MRT `ssgi_*`, `deferred_records_0..7`, `deferred_resolve_0..7`) into a single uber-shader by binding dummy textures or raising the Vulkan 1.0 floor. Under Vulkan 1.0 without `VK_EXT_descriptor_indexing`, unused statically-referenced samplers still require valid bound descriptors, which would inflate `descriptor_writes` (hard-gated at `max_pct: 0` in `tests/performance/gate_policy.json`). Descriptor-varying uber-shader consolidation is explicitly deferred to future Bindless / Descriptor Indexing work.
- Raising the SPIR-V 1.0 / Vulkan 1.0 device floor ([ADR-0028](../adr/0028-shader-system-source-language-and-compiler.md)) or linking the Slang compiler library in-process ([ADR-0029](../adr/0029-shader-system-build-time-compilation-boundary.md)).
- Runtime shader compilation, shader hot-reloading, or Debug/Release shader optimization variants ([ADR-0031](../adr/0031-shader-system-artifact-versioning-and-reproducibility.md)).
- Removing legacy `BootstrapConfig` per-shader-path fields or legacy `ATLANTIS_<name>_SHADER_OUTPUT_DIR` CMake variables needed by existing `tests/image_regression/`, `tests/vulkan_backend/`, `tests/runtime/`, and `examples/` targets in this PR (kept compatible while `atlantis_runtime`, `atlantis_runtime_android`, and `SceneRenderPipeline` move to the manifest).
- Modifying `cofactorNormal()` or lighting/BRDF math in the 11 lit shaders.

## Requirements

### Functional

- **R1 — RHI & Vulkan Backend Specialization Constants (`Core` Vulkan 1.0 / SPIR-V 1.0).**
  - Add plain, backend-agnostic `atlantis::rhi::SpecializationConstant{std::uint32_t constantId = 0; std::uint32_t value = 0;}` (4-byte scalar word encoding `uint32_t`, `int32_t`, `bool` as `0`/`1`, or `float` via `std::bit_cast<std::uint32_t>`) and two defaulted, additive spans `vertexSpecializationConstants` and `fragmentSpecializationConstants` to `PipelineCreateParams` in `src/rhi/include/atlantis/rhi/types.h` (keeping `debugName` last per [ADR-0115](../adr/0115-rhi-instrumentation-boundary.md)).
  - Wire `VkSpecializationInfo` / `VkSpecializationMapEntry` onto `VkPipelineShaderStageCreateInfo::pSpecializationInfo` for both vertex and fragment stages in `VulkanDevice::createPipeline()`. Return `PipelineCreateError::PipelineCreationFailed` cleanly (never assert/UB) if duplicate `constantId` values are passed for the same stage.
  - Extend `atlantis::shader_system::ReflectionMetadata` (`reflection_metadata.h` / `reflection_loader.cpp` / `slang_json_transform.cpp`) with an optional `specializationConstants` array (`{constantId, name, type}` where `type` is `Bool | Uint32 | Int32 | Float32`), parsed from Slang's `"kind": "specializationConstant"` entries while remaining backwards-compatible with v1 JSON fixtures lacking that array.

- **R2 — Layout-Invariant Variant Consolidation via Specialization Constants & Dead-Variant Removal.**
  - **PBR IBL `without_specular` (46 pairs / 92 `.spv` eliminated):** Replace `#ifdef ATLANTIS_OMIT_TARGET_ENVIRONMENT_SPECULAR` in `shaders/pbr_ibl/pbr_ibl.slang` and `shaders/pbr_ibl_normal_map/pbr_ibl_normal_map.slang` with `[[vk::constant_id(0)]] const bool kOmitEnvironmentSpecular = false;`. Delete the 6 wrapper files `shaders/metallic_environment_diagnostic/without_specular_pbr_ibl*.slang` and remove `specularDiagnosticBaseContract()` from `compile_and_validate.cpp`. Pass `{.constantId = 0, .value = 1}` in `frame_capture.cpp` and `SceneRenderPipeline` when `omitEnvironmentSpecular == true`, reusing the existing production `pbr_ibl*` / `local_shadow` / `ao` / `ssgi` SPIR-V modules without altering descriptor set layouts or bindings.
  - **Output Transform consolidation (16 `.spv` → 6 `.spv`, -10 `.spv`):** Unify `output_transform_unorm.slang` and `output_transform_srgb.slang` into one authoritative source `shaders/output_transform/output_transform.slang` using `[[vk::constant_id(0)]] const bool kEncodeSrgb` (default controllable by `-D ATLANTIS_OUTPUT_ENCODE_SRGB_DEFAULT=0|1`) and `[[vk::constant_id(1)]] const bool kApplyShadowGrade = false;`. Compile:
    1. Base pair `output_transform_unorm` (`kEncodeSrgb` default `true`, 4B push, 1 sampler — preserving existing legacy fixture/example callers untouched),
    2. Base pair `output_transform_srgb` (`kEncodeSrgb` default `false`, 4B push, 1 sampler — preserving existing legacy fixture/example callers untouched),
    3. Fragment-only `output_transform_shadow_grade` (16B push, 1 sampler, specialized via `kEncodeSrgb` for both unorm and sRGB targets),
    4. Fragment-only `output_transform_look_lut` (20B push, 2 samplers, specialized via `kEncodeSrgb` and `kApplyShadowGrade` for all 4 combinations of unorm/sRGB × shadow-grade off/on; `Renderer::drawFrame()` pushes the uniform 20-byte LUT payload with zeroed grade fields when shadow-grade is off).
  - **Deferred Copy consolidation (2 `.spv` eliminated):** Replace `#if defined(ATLANTIS_DEFERRED_COPY)` in `shaders/temporal_antialiasing/taa_composite.slang` with `[[vk::constant_id(0)]] const bool kExactTexelLoad = false;`, reusing `taa_composite` with `{.constantId = 0, .value = 1}` for Deferred blend copy.
  - **Dead diagnostic SSGI removal (5 pairs / 10 `.spv` eliminated):** Remove the accidental generation of `ssgi_base_color_diagnostic`, `ssgi_glass_opacity_diagnostic`, `ssgi_metallic_map`, `ssgi_normal_roughness_roughness_map`, and `ssgi_normal_roughness_shading_normal_map`.

- **R3 — Stage-Decoupled Compilation, Native `-D` Defines, and Data-Driven Compiler Contracts.**
  - Extend `SlangCompileRequest` / `buildSlangcArgv()` (`src/shader_system/`) with `std::vector<std::string> defines;` emitted as `-D`, `<NAME[=VALUE]>` arguments (preserving all non-revisable ADR-0028/0030 flags: `-target spirv`, `-profile spirv_1_0`, `-warnings-disable 50011`, never `-fvk-use-entrypoint-name`).
  - Extend `atlantis_shader_compiler` (`src/tools/shader_compiler/`) with:
    1. Repeatable `--define=<NAME[=VALUE]>` (eliminating all 153 CMake `file(GENERATE)` wrapper `.slang` files and all 12 checked-in `#define / #include` wrapper `.slang` files in `shaders/pbr_ibl*`, `shaders/pbr_direct_lit*`, and `shaders/metallic_environment_diagnostic/`).
    2. Fragment-only variant mode (`--vertex-reflection=<path>` instead of `--vertex-entry=<name>`): compiles and `spirv-val`-validates ONLY the fragment stage, loads the shared base vertex shader's `.vert.refl.json`, runs identical fragment descriptor-contract, fragment push-constant, and cross-stage varying interface (`vertex.varyingOutputLocations ⊇ fragment.varyingInputLocations`) checks, and publishes `<name>.frag.spv`, `<name>.frag.refl.json`, and `<name>.stamp` atomically.
    3. Explicit data-driven contract flags (`--uniform-stages=none|vertex|fragment|vertex+fragment`, `--sampler-count=N`, `--vertex-push-bytes=N`, `--fragment-push-bytes=N`, optional `--spec-constant=<id>:<bool|uint32|int32|float32>` repeatable) alongside existing `--expected-contract=<name>` support so legacy tool tests remain green while new/registry shaders need zero C++ edits in `compile_and_validate.cpp`.
  - Remove all recursive regex self-calls from `atlantis_add_slang_shader_pair()` in `src/shader_system/CMakeLists.txt` and provide a companion non-recursive `atlantis_add_slang_fragment_variant()` CMake function.

- **R4 — Declarative Shader Registry (`shaders/CMakeLists.txt`) & Portable `shader_manifest.json`.**
  - Consolidate shader target declarations from the 30 micro `shaders/*/CMakeLists.txt` files and `src/runtime/deferred_frame_shaders.cmake` into one declarative registry `shaders/CMakeLists.txt` (added via one `add_subdirectory(shaders)` in root `CMakeLists.txt`), registering every shader's logical ID, source path, shared vertex owner (for fragment-only variants), compile defines, explicit contract, and package groups (`core`, `android`, `windows_deferred`, `windows_diagnostic`, `windows_probe`), and emitting:
    - Aggregate CMake targets `atlantis_all_shaders` and `atlantis_runtime_shaders`,
    - One configuration-independent `${CMAKE_BINARY_DIR}/shaders/shader_manifest.json` (`schemaVersion: 1`) listing every entry's logical `id`, forward-slash relative `vertexSpirv`, `vertexReflection`, `fragmentSpirv`, `fragmentReflection` paths (relative to the manifest's directory — zero host absolute paths per [ADR-0031](../adr/0031-shader-system-artifact-versioning-and-reproducibility.md)), and `groups`.
  - Retain CMake `ATLANTIS_<name>_SHADER_OUTPUT_DIR` exports for legacy test/example targets that have not yet migrated to the manifest.
  - Add `<atlantis/shader_system/shader_manifest.h>` and `loadShaderManifest()` in `Atlantis::ShaderSystem` (`Core`-only): validates `schemaVersion`, unique non-empty IDs, and safe relative paths (rejecting absolute paths or `..` traversal), resolves stage paths against `manifestPath.parent_path()`, and filters entries by group.

- **R5 — Manifest-Driven Runtime, Renderer, and Android Consumption.**
  - **Runtime (`src/runtime/`):**
    - Add `std::string shaderManifestPath;` to `BootstrapConfig`. Pass ONE compile definition `ATLANTIS_RUNTIME_SHADER_MANIFEST_PATH="${ATLANTIS_SHADER_MANIFEST_PATH}"` and ONE dependency `atlantis_runtime_shaders` in `src/runtime/CMakeLists.txt` (replacing the 27 `ATLANTIS_RUNTIME_*_SHADER_DIR` definitions and 50+ target deps).
    - Update `src/runtime/main.cpp` to set `config.shaderManifestPath = ATLANTIS_RUNTIME_SHADER_MANIFEST_PATH;` (deleting ~180 lines of manual shader path assembly), while `RuntimeApplication::initializeSteps()` loads `ShaderManifest` once to populate `RenderPipelineShaderSet` (keeping legacy per-field `BootstrapConfig` paths working as fallback for unit/smoke tests that populate `BootstrapConfig` directly).
    - Update `frame_capture.cpp` and `deferred_opaque_probe.cpp` to resolve diagnostic/probe shaders via `ShaderManifest` / `ShaderArtifactTable` and pass `{.constantId = 0, .value = 1}` for `omitEnvironmentSpecular`.
  - **Renderer (`src/renderer/`):**
    - Add a plain, `ShaderSystem`-free `ShaderArtifactPaths{std::filesystem::path vertexSpirv; std::filesystem::path fragmentSpirv;}` and `ShaderArtifactTable` (`std::unordered_map<std::string, ShaderArtifactPaths>`) on `RenderPipelineShaderSet`.
    - Replace all ad-hoc `shaders_.localShadowShaderDirectory.parent_path() / ...` and `shaders_.deferredShaderDirectory / ...` path synthesis in `scene_render_pipeline.cpp`, `view_effects.cpp`, and `deferred_frame.cpp` with canonical logical-ID lookups into `ShaderArtifactTable`, automatically pairing each fragment-only variant with its manifest-declared shared base vertex `.vert.spv` and applying specialization constants (`kOmitEnvironmentSpecular`, `kEncodeSrgb`, `kApplyShadowGrade`, `kExactTexelLoad`).
    - Keep `Atlantis Renderer`'s link closure strictly `Core + RHI + RenderGraph` (still guarded by `tests/renderer/module_boundary_tests.cpp`).
  - **Android (`android/app/build.gradle` & `src/runtime/android/android_main.cpp`):**
    - Update `packageAtlantisAssets` in `android/app/build.gradle` to read `${atlantisBuildDir}/shaders/shader_manifest.json` and copy every unique artifact referenced by `"android"`-group entries plus `shader_manifest.json` itself (mirroring `integrated_showcase_demo.catalog.txt` closure packaging), deleting the ~115-line duplicated `namedAssetRelativePaths` shader list.
    - Add `extractShaderManifest()` beside `extractCatalogClosure()` in `src/runtime/android/asset_extraction.*` and update `android_main.cpp` to extract the manifest closure and set `config.shaderManifestPath`, deleting ~200 lines of hand-maintained shader path literals.

### Non-functional

- **Performance:**
  - **Build performance:** Total compiled `.spv` count drops from **410 → 186** (`-54.6%`); vertex compilations drop from **205 → 37** (`-82.0%`); total `slangc` + `spirv-val` launches drop from **820 → 372** (`-54.6%`); generated wrapper `.slang` files drop from **153 → 0**.
  - **Runtime performance:** Zero extra descriptor bindings, zero extra `descriptor_writes`, zero extra per-frame allocations, and zero runtime branching overhead (driver folds specialization constants at pipeline creation). Paired Release `atlantis_runtime --gate --json` on Bistro must pass with exact `0` delta across all 13 gated hardware/recording counters and no CPU regression.
- **Memory:** No additional GPU buffers, textures, or descriptor sets. Slightly reduced on-disk/APK shader package footprint (~186 vs 410 `.spv` files) and lower host-side SPIR-V file read I/O.
- **Portability (Vulkan-only Phase 1):** Core Vulkan 1.0 / SPIR-V 1.0 only (`spirv-val --target-env vulkan1.0` mandatory for every emitted `.spv`). `shader_manifest.json` contains only forward-slash relative paths and compiles identically across Windows and Android targets (`atlantis_renderer` and `atlantis_runtime_host` stay platform-uniform).
- **Validation:** Fatal Vulkan Validation Layers (VVL) clean across every GPU test, specialization-constant pipeline creation path, diagnostic capture, Deferred/Forward effect path, and Editor integration test.

## Validation Evidence (Direct Toolchain Probe)

Before proposing specialization constants and `-D` defines under [ADR-0028](../adr/0028-shader-system-source-language-and-compiler.md)'s SPIR-V 1.0 baseline, both mechanisms were exercised directly against the repository's installed Vulkan SDK **`1.4.357.0`** (`slangc 2026.13.1-1-g84792eb15`, `spirv-val`, `spirv-dis`):

1. A test module declaring `[[vk::constant_id(0)]] const uint kFlags = 0u;` and `[[vk::constant_id(1)]] const bool kEncodeSrgb = false;` compiled with `slangc -target spirv -profile spirv_1_0 -warnings-disable 50011 -stage fragment -entry fragmentMain -reflection-json ...` exited **`0`**.
2. `spirv-val --target-env vulkan1.0` on the emitted `.frag.spv` exited **`0`**.
3. `spirv-dis` confirmed standard SPIR-V 1.0 instructions: `OpDecorate %kFlags SpecId 0`, `OpDecorate %kEncodeSrgb SpecId 1`, `OpSpecConstant %uint 0`, `OpSpecConstantOp`, and `OpSpecConstantFalse %bool`.
4. `-reflection-json` cleanly emitted `{"name": "kFlags", "binding": {"kind": "specializationConstant", "index": 0}, "type": {"kind": "scalar", "scalarType": "uint32"}}` and `{"name": "kEncodeSrgb", "binding": {"kind": "specializationConstant", "index": 1}, "type": {"kind": "scalar", "scalarType": "bool"}}` with `"used": 1` under `entryPoints[].bindings[]`.
5. `slangc -target spirv -profile spirv_1_0 -warnings-disable 50011 -D ATLANTIS_TEST=1 ...` exited **`0`** (179 ms), confirming native preprocessor defines replace CMake `file(GENERATE)` wrappers cleanly.

## Proposed Design

```mermaid
flowchart LR
  subgraph Build["Build Time (Host Only — Windows)"]
    Reg["shaders/CMakeLists.txt\n(Single Declarative Registry)"]
    CLI["atlantis_shader_compiler\n(--define, --vertex-reflection,\ndata-driven contract validation)"]
    Slang["slangc (-profile spirv_1_0, -D)\n+ spirv-val (--target-env vulkan1.0)"]
    Out["build/shaders/\n37 .vert.spv + 149 .frag.spv\n+ .refl.json + shader_manifest.json"]
    Reg --> CLI --> Slang --> Out
  end

  subgraph Runtime["Runtime / Android Composition Root"]
    Manifest["Atlantis::ShaderSystem\nloadShaderManifest() (Core-only)"]
    App["RuntimeApplication / android_main\nBuilds RenderPipelineShaderSet\n+ ShaderArtifactTable"]
    Out --> Manifest --> App
  end

  subgraph Renderer["Atlantis Renderer (Core + RHI + RenderGraph)"]
    SRP["SceneRenderPipeline\nLookup by logical ID\n+ SpecializationConstant spans"]
    RHI["Atlantis RHI / VulkanBackend\ncreatePipeline(VkSpecializationInfo)"]
    App -->|"plain ShaderArtifactTable"| SRP --> RHI
  end
```

### Artifact Count Accounting (`origin/main` `c5803856` → Spec 0197)

| Category | Current (`.vert` + `.frag` = `.spv`) | After Spec 0197 | Mechanism |
|---|---:|---:|---|
| Dead diagnostic `ssgi_*` | 5 + 5 = 10 | 0 | Wildcard regex eliminated |
| `without_specular_*` (`metallic_env` / `local_shadow` / `ao` / `ssgi`) | 46 + 46 = 92 | 0 | `[[vk::constant_id(0)]] kOmitEnvironmentSpecular` |
| `output_transform_*` (`unorm`/`srgb`/`shadow_grade`/`look_lut`) | 8 + 8 = 16 | 2 + 4 = 6 | Unified `.slang` + `kEncodeSrgb` / `kApplyShadowGrade` + frag-only |
| `deferred_copy` | 1 + 1 = 2 | 0 | Merged into `taa_composite` via `kExactTexelLoad` |
| All other fragment variants (`occlusion`/`packed`/`local_shadow`/`ao`/`planar`/`ssgi`/`deferred_*`) | 110 + 110 = 220 | 0 + 110 = 110 | Fragment-only compilation sharing base `.vert.spv` |
| Other base shader pairs (own unique `.vert.spv`) | 35 + 35 = 70 | 35 + 35 = 70 | Base pairs compile both stages once |
| **Total `.spv` files** | **205 + 205 = 410** | **37 + 149 = 186 (-54.6%)** | **-168 `.vert.spv` (-82.0%), -56 `.frag.spv` (-27.3%)** |
| Generated wrapper `.slang` files | 153 | **0 (-100%)** | Native `slangc -D` |
| Checked-in `#define/#include` wrapper `.slang` files | 12 | **0 (-100%)** | Native `slangc -D` + specialization constants |

## Architectural Impact

**Yes** — this spec modifies:
1. **Public RHI & Vulkan Backend contract:** Adds `SpecializationConstant` and stage specialization spans to `PipelineCreateParams` (`src/rhi/`) and `VkSpecializationInfo` wiring in `VulkanDevice::createPipeline()` (`src/vulkan_backend/`).
2. **Shader System public schema & build-time contract:** Extends `ReflectionMetadata` with specialization constants, adds `ShaderManifest` / `loadShaderManifest()` to `Atlantis::ShaderSystem`, replaces recursive CMake variant expansion with a single declarative shader registry (`shaders/CMakeLists.txt`), and introduces stage-decoupled fragment-variant compilation + native `-D` defines + data-driven contracts in `atlantis_shader_compiler`.
3. **Runtime / Renderer / Android shader discovery boundary:** Introduces `BootstrapConfig::shaderManifestPath`, manifest-driven Android APK packaging (`android/app/build.gradle`) and extraction (`android_main.cpp`), and a `ShaderSystem`-free `ShaderArtifactTable` on `RenderPipelineShaderSet` in `Atlantis Renderer`.

All architectural decisions, boundary invariants, and ADR extensions are recorded in [ADR 0238](../adr/0238-shader-variant-governance-specialization-constants-and-manifest.md).

## Alternatives Considered

- **Merge all PBR material texture permutations (`normal_map`, `metallic_roughness`, `occlusion`, `local_shadow`, `screen_ao`, `planar`) into one uber-shader with 1×1 dummy textures today:** Rejected. Under Phase 1's Vulkan 1.0 descriptor model (no `VK_EXT_descriptor_indexing`), binding dummy textures to unused slots increases `descriptor_writes` on every draw call (violating Bistro's `max_pct: 0` counter gate) and adds dummy cubemap/atlas plumbing. Wait for Bindless / Descriptor Indexing.
- **Link `slang-compiler.dll` in-process inside `atlantis_shader_compiler` to amortize startup cost:** Rejected. Violates [ADR-0029](../adr/0029-shader-system-build-time-compilation-boundary.md) (shared-library redistribution obligations and COM-style session lifetime complexity). Eliminating 54.6% of `slangc` + `spirv-val` launches via stage deduplication + specialization constants already removes more than half of shader build work while keeping the clean subprocess boundary.
- **Let `Atlantis Renderer` link `Atlantis::ShaderSystem` directly to load `shader_manifest.json`:** Rejected. Directly violates [ADR 0237](../adr/0237-renderer-scene-pipeline-and-view-orchestration-boundary.md) D3 (`Atlantis Renderer` depends strictly on `Core + RHI + RenderGraph` only). Passing a plain `ShaderArtifactTable` from `RuntimeApplication` preserves the module boundary cleanly.
- **Keep 30 micro `shaders/*/CMakeLists.txt` files and only patch the wildcard regex:** Rejected. Leaves the 9-file hand-synchronized CMake/Runtime/Android/Gradle path duplication and 169 redundant vertex compilations unresolved.

## Testing & Verification Plan

Mapped to [docs/process/testing-strategy.md](../process/testing-strategy.md) and R1–R5:

1. **Shader System & Compiler Unit Tests (R1, R3, R4):**
   - `atlantis_shader_system_tests`: `buildSlangcArgv()` `-D` flag ordering tests, `ReflectionMetadata` specialization-constant parse/round-trip tests (including v1 backwards compatibility), `ShaderManifest` load/resolve/group-filter/path-traversal-rejection tests, and built `shader_manifest.json` completeness/deduplication/no-dead-variants tests.
   - `atlantis_shader_compiler_tests`: `--define`, `--vertex-reflection` fragment-only compilation + cross-stage mismatch rejection, and data-driven contract validation tests.
2. **RHI & Vulkan Backend GPU Tests under Fatal VVL (R1):**
   - `atlantis_vulkan_backend_gpu_tests`: unit/GPU tests verifying `SpecializationConstant` changes rendered output across distinct specialization values on the same SPIR-V module under Fatal VVL, and verifying duplicate `constantId` returns `PipelineCreateError::PipelineCreationFailed`.
3. **Renderer & Runtime Unit + Boundary Tests (R4, R5):**
   - `atlantis_renderer_tests`: `module_boundary_tests.cpp` still passes 100% (zero `ShaderSystem` includes in `src/renderer/`), plus `scene_render_pipeline_tests.cpp` verifying canonical manifest logical-ID resolution and completeness against the built `shader_manifest.json`.
   - `atlantis_runtime_tests`: `bootstrap_config_tests.cpp` and `pbr_reflection_cross_check_tests.cpp` pass 100% (including `shaderManifestPath` validation).
4. **Image Regression & Runtime GPU Suites under Fatal VVL (R2, R5):**
   - `atlantis_image_regression_tests` & `atlantis_image_regression_gpu_tests`: 100% pass with **zero golden re-capture** (explicitly exercising `shadow_grade`, `look_lut`, `local_shadow`, `planar_reflection`, and all PBR/output-transform goldens).
   - `ctest -L gpu` (`tests/runtime`) and `ctest -L editor_app`: 100% pass under Fatal VVL, including `captureMetallicEnvironmentDiagnostic` (`kOmitEnvironmentSpecular`), Deferred blend copy (`kExactTexelLoad`), Deferred GI fallback, Forward/Deferred AO/TAA/SSGI/DoF/Planar, and dynamic catalog loading.
5. **Android & Non-Deferred Portability Check (R4, R5):**
   - Verify `shader_manifest.json`'s `"android"` group contains every shader needed by `android_main.cpp`, verify Gradle manifest-parsing task logic and `android_main.cpp` / `asset_extraction.cpp` syntax/portability, and verify non-Deferred compilation of `atlantis_renderer` and `atlantis_runtime_host`.
6. **Paired Release Performance Gate (Non-functional — Performance):**
   - Release `build-prof` paired `atlantis_runtime --gate --json` on Bistro against the implementation base commit must pass (`verdict: "pass"`, `exit_code: 0`) with exact `0` delta across all 13 gated counters (including `descriptor_writes`, `descriptor_set_binds`, `pipeline_binds`, `draw_calls`).

## Risks & Open Questions

- **Risk — Planar reflection vertex shader UBO tail:** `pbr_ibl.slang` and `pbr_direct_lit.slang` conditionally append `float4 planarScreenToUv;` to `CameraUniform` under `#ifdef ATLANTIS_PLANAR_REFLECTION`. Because `vertexMain` never reads `planarScreenToUv`, pairing `planar_*` fragment shaders with the base `pbr_*` `.vert.spv` leaves the vertex shader's `CameraUniform` struct 16 bytes shorter than the bound receiver UBO (bound with `VK_WHOLE_SIZE`), which is legal Vulkan 1.0 (`VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER` allows a buffer larger than the shader's declared block). Will be verified explicitly under Fatal VVL in `shadow_gpu_tests` (`[planar_reflection]`) and `runtime_smoke_gpu_tests`.
- **Risk — Static `without_specular` descriptor usage under VVL:** Converting `#ifdef ATLANTIS_OMIT_TARGET_ENVIRONMENT_SPECULAR` to `if (!kOmitEnvironmentSpecular)` makes `environmentSampler` (binding 2) and `dfgLutSampler` (binding 3) statically present in SPIR-V. Confirmed safe because `frame_capture.cpp` only constructs `omitEnvironmentSpecular` pipelines when `ibl == true` and `drawOne()` always binds `environmentLighting` at bindings 2–3 on every IBL draw. Verified under Fatal VVL in `runtime_smoke_gpu_tests` diagnostic capture tests.
- **Risk — Legacy `tests/runtime/runtime_smoke_gpu_tests.cpp` `checkGiPipelineFallback`:** Currently copies `deferred_opaque_probe/*.spv` excluding `deferred_ssgi_*` to a temp directory to trigger `"ssgi-pipeline"` refusal. Will be updated cleanly in M4 to remove `"deferred/ssgi_*"` entries from `shaders().artifacts` (or filter a temp manifest) while preserving exact refusal behavior.

## Out of Scope / Future Work

- **Bindless / Descriptor Indexing & Material Uber-Shader Consolidation (Recommendation #4 Stage 2):** Once `Atlantis RHI` / `Vulkan Backend` adopt Bindless texture tables and persistent GPU material buffers, the remaining descriptor-varying PBR fragment variants (`normal_map`, `metallic_roughness`, `occlusion`, `local_shadow`, `screen_ao`, `planar`) can collapse further into a single material uber-shader driven by material/pass flags without inflating `descriptor_writes`.
- **Full retirement of legacy `BootstrapConfig` per-shader fields and `ATLANTIS_<name>_SHADER_OUTPUT_DIR` macros:** A small follow-up cleanup PR can migrate the ~27 legacy `tests/image_regression/`, `tests/vulkan_backend/`, and `examples/` callers onto `ShaderManifest` and delete the legacy fields/exports.
- **Shader source deduplication across the 11 lit `.slang` files:** Extracting shared `cofactorNormal()`, `heightFogAmount()`, and `computeClusterIndex()` into `shaders/common/` (and updating `tests/renderer/cofactor_normal_tests.cpp`) is kept out of scope here to avoid mixing source-refactor diffs with build/manifest governance.
