# shaders/

All Atlantis graphics shaders are authored in Slang and declared in the single
top-level declarative registry [shaders/CMakeLists.txt](CMakeLists.txt) (Spec
0197, [ADR 0238](../docs/adr/0238-shader-variant-governance-specialization-constants-and-manifest.md)).

## Variant governance rules

- **Core Vulkan 1.0 / SPIR-V 1.0**: every shader compiles with
  `-profile spirv_1_0 -warnings-disable 50011` and must pass
  `spirv-val --target-env vulkan1.0`.
- **No per-directory micro `CMakeLists.txt` or `#define / #include` wrapper
  `.slang` files**: declare base vertex+fragment pairs with
  `atlantis_declare_base_shader()` and fragment-only permutations with
  `atlantis_declare_fragment_variant()` using native `-D` defines and explicit
  data-driven descriptor/push-constant contracts.
- **Stage deduplication**: variants sharing an identical vertex stage compile
  only their fragment stage (`--vertex-reflection=<base>.vert.refl.json`),
  cross-checking stage varyings against the base vertex reflection.
- **Specialization constants for layout-invariant toggles**: use
  `[[vk::constant_id(N)]]` for switches that do not alter descriptor bindings
  or vertex inputs (e.g., `kOmitEnvironmentSpecular`, `kEncodeSrgb`,
  `kApplyShadowGrade`, `kExactTexelLoad`).
- **Portable runtime discovery**: configuring `shaders/CMakeLists.txt` emits
  `${CMAKE_BINARY_DIR}/shaders/shader_manifest.json` (`schemaVersion: 1`) with
  relative artifact paths and deployment groups (`core`, `runtime`, `android`,
  `windows_diagnostic`, `windows_deferred`), consumed by Windows Runtime,
  Android packaging/extraction, and tests.

Do not add shader files or variant axes here without a linked spec and plan.
See [AGENTS.md](../AGENTS.md).
