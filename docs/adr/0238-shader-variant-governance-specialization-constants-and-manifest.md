# ADR 0238: Shader Variant Governance, SPIR-V 1.0 Specialization Constants, Stage Deduplication, and Declarative Shader Manifest

- **Status:** Proposed
- **Date:** 2026-12-14
- **Deciders:** slmao
- **Acceptance:** pending
- **Related Spec:** [Spec 0197](../specs/0197-shader-variant-governance-and-manifest.md) (`Draft`)
- **Related ADR(s):**
  - Extends [ADR-0028](0028-shader-system-source-language-and-compiler.md) (retains Slang + SPIR-V 1.0 + Policy S + mandatory `spirv-val --target-env vulkan1.0`; adds native `-D` defines and SPIR-V 1.0 specialization constants)
  - Extends [ADR-0029](0029-shader-system-build-time-compilation-boundary.md) (keeps `Atlantis Tools` CLI as the sole `slangc`/`spirv-val` subprocess launcher; adds fragment-only stage compilation and data-driven CLI contracts)
  - Extends [ADR-0030](0030-shader-system-reflection-strategy-and-rhi-boundary.md) (extends `ReflectionMetadata` with specialization-constant reflection; extends `PipelineCreateParams` with backend-agnostic specialization constants while keeping RHI free of SPIR-V parsing)
  - Extends [ADR-0031](0031-shader-system-artifact-versioning-and-reproducibility.md) (adds one configuration-independent, relative-path `shader_manifest.json` under `${CMAKE_BINARY_DIR}/shaders/` as the single build-tree artifact index)
  - Refines [ADR-0080](0080-android-asset-delivery-and-composition-root-boundary.md) (replaces hand-duplicated shader relative-path lists in `android/app/build.gradle` and `android_main.cpp` with manifest-group-driven packaging and extraction)
  - Preserves [ADR 0237](0237-renderer-scene-pipeline-and-view-orchestration-boundary.md) D3 (`Atlantis Renderer` stays strictly `Core + RHI + RenderGraph` only, consuming shaders via a plain `ShaderArtifactTable`)

Record one decision and its rationale. Follow the
[ADR lifecycle](README.md); keep approval discussion and execution evidence in
PRs. After acceptance, a changed decision requires a new superseding ADR.

## Context

- Measured on `origin/main` (`c5803856`), Atlantis's shader build compiles **205 shader pairs = 410 `.spv` files** and **410 `.refl.json` files** (**820 `slangc` + `spirv-val` subprocesses**), plus **153 CMake `file(GENERATE)` wrapper `.slang` files** and **12 checked-in 2–3 line `#define / #include` wrappers**.
- SHA-256 inspection of the build tree reveals three compounding causes of this explosion:
  1. **Unconditional pair compilation:** `atlantis_add_slang_shader_pair()` compiles both `vertexMain` and `fragmentMain` for every fragment-only variant. Only **36 of 205 `.vert.spv` files** are unique (`pbr_ibl.vert.spv` is compiled 48 times; `pbr_ibl_normal_map.vert.spv` 44 times); **169 vertex compilations are byte-identical duplicates**.
  2. **Compile-time `#ifdef` expansion of layout-invariant flags:** `ATLANTIS_OMIT_TARGET_ENVIRONMENT_SPECULAR` alone spawns **46 pairs (92 `.spv`, 22.4% of all shaders)** despite keeping the exact production descriptor set layout; `output_transform_{unorm,srgb}` + `shadow_grade` + `look_lut` compile 16 `.spv` across two duplicated `.slang` sources; `deferred_copy` duplicates `taa_composite`.
  3. **Hidden wildcard regex recursion & 9-file scattered path plumbing:** `src/shader_system/CMakeLists.txt` recursively generates variants via `EXPECTED_CONTRACT` regexes (accidentally generating 5 dead `ssgi_*` diagnostic shader pairs = 10 `.spv`), while shader paths and target dependencies are hand-duplicated across 30 `shaders/*/CMakeLists.txt`, `src/runtime/CMakeLists.txt` (27 macros + 50+ target deps), `bootstrap_config.h` (92 fields), `main.cpp`, `android_main.cpp`, `android/app/build.gradle`, `compile_and_validate.cpp`, and `SceneRenderPipeline`'s `parent_path()` directory traversal.
- At the same time, two hard constraints govern what can be consolidated in Phase 1:
  - **Vulkan 1.0 / SPIR-V 1.0 floor ([ADR-0028](0028-shader-system-source-language-and-compiler.md)):** No Vulkan 1.2 / `VK_EXT_descriptor_indexing` requirement may be introduced silently.
  - **Zero-regression counter gate (`tests/performance/gate_policy.json`):** `descriptor_writes`, `descriptor_set_binds`, `pipeline_binds`, and `draw_calls` are gated at `max_pct: 0`. Collapsing descriptor-varying material permutations by binding dummy textures would violate this gate.

## Decision

1. **Adopt core Vulkan 1.0 / SPIR-V 1.0 Specialization Constants across RHI, Vulkan Backend, and Shader System (extends ADR-0028, ADR-0030).**
   - Add `atlantis::rhi::SpecializationConstant{std::uint32_t constantId; std::uint32_t value;}` and optional `vertexSpecializationConstants` / `fragmentSpecializationConstants` spans on `PipelineCreateParams`.
   - Wire `VkSpecializationInfo` in `VulkanDevice::createPipeline()`, failing cleanly with `PipelineCreateError::PipelineCreationFailed` on duplicate `constantId` within a stage.
   - Reflect Slang `"kind": "specializationConstant"` entries into `ReflectionMetadata::specializationConstants` (backwards-compatible optional array).
   - **Rule for specialization-constant consolidation:** Collapse any feature switch onto `[[vk::constant_id(N)]]` when it does **not** alter vertex input attributes, descriptor set binding layouts, or color attachment counts — specifically:
     - `kOmitEnvironmentSpecular` (id `0`) in `pbr_ibl.slang` and `pbr_ibl_normal_map.slang` (eliminating all 46 `without_specular_*` pairs / 92 `.spv`),
     - `kEncodeSrgb` (id `0`) and `kApplyShadowGrade` (id `1`) in unified `shaders/output_transform/output_transform.slang` (collapsing `shadow_grade_*` and `look_lut_*` / `shadow_look_lut_*` from 12 `.spv` to 2 fragment modules),
     - `kExactTexelLoad` (id `0`) in `taa_composite.slang` (eliminating `deferred_copy`).
   - Keep *descriptor-varying*, *vertex-input-varying*, and *MRT-count-varying* variants as explicit compiled fragment variants until a future Bindless / Descriptor Indexing spec removes per-slot descriptor-write overhead.

2. **Decouple Vertex and Fragment Variant Compilation and Use Native `slangc -D` Defines (extends ADR-0028, ADR-0029).**
   - Support `--define=<NAME[=VALUE]>` in `atlantis_shader_compiler` → `SlangCompileRequest::defines` → `slangc -D`, retiring all 153 CMake `file(GENERATE)` wrapper `.slang` files and all 12 checked-in `#define / #include` wrapper `.slang` files.
   - Add fragment-only compilation mode (`--vertex-reflection=<base.vert.refl.json>`) to `atlantis_shader_compiler`: compiles and `spirv-val`-validates only the fragment stage while preserving full fragment descriptor-contract, push-constant, and cross-stage varying interface (`vertex.varyingOutputLocations ⊇ fragment.varyingInputLocations`) checks against the shared base vertex reflection artifact.
   - Add explicit data-driven contract CLI flags (`--uniform-stages`, `--sampler-count`, `--vertex-push-bytes`, `--fragment-push-bytes`, `--spec-constant`) alongside legacy `--expected-contract` so adding a new shader no longer requires C++ edits in `compile_and_validate.cpp`.
   - Remove all hidden recursive regex expansion from `atlantis_add_slang_shader_pair()` in `src/shader_system/CMakeLists.txt` and add a pure, non-recursive `atlantis_add_slang_fragment_variant()` helper.

3. **Establish One Declarative Shader Registry (`shaders/CMakeLists.txt`) Emitting a Portable `shader_manifest.json` (extends ADR-0031; refines ADR-0080).**
   - Declare all production, effect, Deferred, and diagnostic shaders in one declarative `shaders/CMakeLists.txt` registry (replacing the 30 micro `shaders/*/CMakeLists.txt` files and `src/runtime/deferred_frame_shaders.cmake`), with explicit logical IDs, shared vertex owners, defines, contracts, and package groups (`core`, `android`, `windows_deferred`, `windows_diagnostic`, `windows_probe`).
   - Emit aggregate build targets (`atlantis_all_shaders`, `atlantis_runtime_shaders`) and one configuration-independent `${CMAKE_BINARY_DIR}/shaders/shader_manifest.json` (`schemaVersion: 1`) containing strictly portable forward-slash relative paths (zero host-machine absolute paths).
   - Place `ShaderManifest` and `loadShaderManifest()` inside `Atlantis::ShaderSystem` (`Atlantis::Core`-only, rejecting absolute paths and `..` traversal).

4. **Consume `ShaderManifest` at Composition Roots and Pass a `ShaderSystem`-Free `ShaderArtifactTable` into `Atlantis Renderer` (preserves ADR 0237 D3).**
   - `BootstrapConfig` gains `std::string shaderManifestPath;` (backed by one `ATLANTIS_RUNTIME_SHADER_MANIFEST_PATH` macro and one `atlantis_runtime_shaders` dependency in `src/runtime/CMakeLists.txt`), while retaining legacy per-path fields as fallback for existing unit/smoke tests.
   - `RuntimeApplication::initializeSteps()` loads `ShaderManifest` once and passes a plain `ShaderArtifactTable` (`logical id → {vertexSpirvPath, fragmentSpirvPath}`) inside `RenderPipelineShaderSet`, keeping `Atlantis Renderer` strictly `Core + RHI + RenderGraph` only and eliminating `parent_path()` directory traversal in `src/renderer/`.
   - `android/app/build.gradle` packages `"android"`-group files dynamically from `shaders/shader_manifest.json` (mirroring `integrated_showcase_demo.catalog.txt` closure packaging), and `android_main.cpp` extracts the manifest closure via one `extractShaderManifest()` call.

## Consequences

### Positive

- Reduces compiled SPIR-V artifacts from **410 → 186** (`-54.6%`), vertex compilations from **205 → 37** (`-82.0%`), `slangc`/`spirv-val` subprocesses from **820 → 372** (`-54.6%`), generated wrapper `.slang` files from **153 → 0**, and checked-in wrapper `.slang` files from **12 → 0**.
- Eliminates all 5 dead diagnostic SSGI shader pairs and makes accidental wildcard variant multiplication structurally impossible.
- Collapses adding a new shader or variant from **9 synchronized files across 4 build/code layers** to **2–3 files** (`.slang` source, declarative entry in `shaders/CMakeLists.txt`, and Renderer pass code), with automated CTest verification of manifest completeness.
- Preserves core Vulkan 1.0 / SPIR-V 1.0 compatibility, Fatal VVL cleanliness, all module boundaries, zero golden-image changes, and exact `0` delta across all 13 Bistro performance counters.

### Negative / Trade-offs

- Descriptor-varying PBR fragment variants (`normal_map`, `metallic_roughness`, `occlusion`, `local_shadow`, `screen_ao`, `planar`, Forward 3-MRT `ssgi_*`) remain explicitly enumerated in `shaders/CMakeLists.txt` (~149 `.frag.spv`) until a future Bindless / Descriptor Indexing architecture lands.
- `BootstrapConfig` and `shaders/CMakeLists.txt` temporarily retain legacy per-path fields / `ATLANTIS_<name>_SHADER_OUTPUT_DIR` exports so ~27 legacy test/example targets keep building without mechanical churn in this PR.
- `VulkanDevice::createPipeline()` performs one small stack/vector marshal of `VkSpecializationMapEntry` per specialized pipeline creation (startup/lazy pipeline build time only; zero per-frame cost).

## Alternatives Considered

- **Single PBR uber-shader with dummy 1×1 textures for unused slots:** Rejected for Phase 1 because Vulkan 1.0 without `VK_EXT_descriptor_indexing` requires valid bound descriptors for statically-referenced samplers, which increases `descriptor_writes` and fails Bistro's `max_pct: 0` counter gate.
- **In-process `slang-compiler.dll` library linkage:** Rejected because [ADR-0029](0029-shader-system-build-time-compilation-boundary.md) explicitly avoided shared-library redistribution and COM session lifetime management; eliminating 54.6% of compilations achieves large build savings without reversing ADR-0029.
- **Let `Atlantis Renderer` load `shader_manifest.json` directly via `Atlantis::ShaderSystem`:** Rejected because it breaks [ADR 0237](0237-renderer-scene-pipeline-and-view-orchestration-boundary.md) D3 (`Renderer` links `Core + RHI + RenderGraph` only).
- **Generate C++ header tables instead of a runtime `shader_manifest.json`:** Rejected because Android packages Windows-built artifacts into an APK without running the Windows shader CMake subtree ([ADR-0080](0080-android-asset-delivery-and-composition-root-boundary.md)); a portable relative-path JSON manifest serves Windows Runtime, Android Runtime, Gradle APK packaging, and CTests from the exact same file.
