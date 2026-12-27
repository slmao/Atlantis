# Plan 0329: Platform-Targeted Texture Compression (BC7 Desktop / ASTC 4×4 Mobile & Apple) and Cook-Time Mipmap Generation

- **Spec:** [Spec 0329](../specs/0329-platform-texture-compression-bc7-astc-and-mipmaps.md)
- **Status:** Approved
- **Author:** slmao (drafted with Antigravity)
- **Joint Human Review:** slmao, 2026-12-27 (approved Spec 0329, ADR 0363, and Plan 0329; authorized implementation through verification and PR)

## Objective

Implement RHI/Vulkan/AssetSystem `ASTC 4×4` (`.atex` v5) + multi-mip `Rgba8`, host-only cook-time mipmap generation + BC7/ASTC 4×4 compression in `atlantis_asset_cooker`, and automatic platform-targeted selection (`win-x64`/`linux-x64` → BC7, `android`/`macos`/`ios` → ASTC 4×4) in `atlantis_project`.

## Milestones / Task Breakdown

1. **RHI + Vulkan Backend (`ASTC 4×4` & Device Features — R1):**
   - Add `SampledTextureFormat::Astc4x4Unorm` / `Astc4x4Srgb`, `toVkFormat()` mappings, and `ElementLayout{16, 4}` entries.
   - Query and conditionally enable `textureCompressionBC` and `textureCompressionASTC_LDR` in `VulkanDevice::create()`, gating `createSampledTexture()` on the enabled feature.
   - Add unit tests for ASTC 4×4 format mapping, upload-region validation (including 2×2/1×1 mips), and feature-gate refusal.
2. **Asset System + Runtime (`.atex` v5 `Astc4x4` & Multi-Mip `Rgba8` — R2):**
   - Add `TextureDataLayout::Astc4x4`, `kAstc4x4TextureArtifactSchemaVersion = 5`, metadata `astc4x4`, `cookTextureAstc4x4()`, and `cookTextureRgba8WithMips()`.
   - Wire `TextureDataLayout::Astc4x4` in `Runtime::material_realization.cpp` (and any exhaustive switches across tests/tools).
   - Add Asset System round-trip & malformed-header unit tests.
3. **Host-Only Texture Codecs & Mipmap Generator (`atlantis_asset_cooker` — R3, R4):**
   - Add `cmake/AtlantisTextureCodecs.cmake` (host-only `if(NOT ANDROID)`) fetching pinned `bc7enc_rdo` and `ARM-software/astc-encoder` tarballs with SHA-256 hashes.
   - Implement `src/tools/asset_cooker/texture_processing.{h,cpp}`: sRGB/linear/normal mip chain generator + deterministic multi-threaded BC7 and ASTC 4×4 encoders.
   - Extend `cook_command.{h,cpp}` CLI with `--texture-format=rgba8|bc7|astc4x4|auto`, `--target-platform=...`, `--generate-mips=on|off`, `--texture-usage=color|normal|data`, `--strict-compression`, and graceful `Rgba8` fallback for non-4-aligned dimensions.
   - Add cooker unit tests for mip quality (sRGB linearity, normal renormalization), BC7/ASTC determinism, non-4-aligned fallback, and `.dds` → `astc4x4` rejection.
4. **`gltf_importer` & `project_cli` Platform Wiring (R5):**
   - Emit texture usage (`color`/`normal`/`data`) in `gltf_importer`'s `cook_manifest.txt` and parse it in `asset_cooker --kind=cook-manifest`.
   - Extend `project_model` (`atlantis.project.json`: `textureCompression`, `generateMipmaps`) and `project_cli` (`cook`, `build`, `publish`) to resolve `windows`/`linux` → `bc7` and `android`/`macos`/`ios` → `astc4x4`, isolate target cooked directories, and include format/mip settings in `.atlantis_cook_stamp`.
5. **Verification, SDK Rebuild & Tidefront Re-Cook Check:**
   - Run full Catch2 test suites (`asset_system`, `rhi`/`vulkan_backend`, `asset_cooker`, `gltf_importer`, `project_cli`), headless GPU multi-mip BC7-from-PNG VVL test, and image regression golden check.
   - Reinstall local SDK and verify Tidefront re-cook + RenderDoc VRAM & mip verification.

## Files / Modules Touched (expected)

- `cmake/AtlantisTextureCodecs.cmake`, `CMakeLists.txt`
- `src/rhi/include/atlantis/rhi/types.h`
- `src/vulkan_backend/src/sampled_texture_format_mapping.cpp`, `vulkan_sampled_texture.cpp`, `vulkan_device.cpp`, `vulkan_device.h`
- `src/asset_system/include/atlantis/asset_system/{texture_types.h,texture_artifact.h,cook_texture.h}`
- `src/asset_system/src/{texture_artifact.cpp,texture_metadata.cpp,cook_texture.cpp}`
- `src/runtime/src/material_realization.cpp`
- `src/tools/asset_cooker/{CMakeLists.txt,main.cpp,cook_command.h,cook_command.cpp,texture_processing.h,texture_processing.cpp}`
- `src/tools/gltf_importer/material_import.cpp`
- `src/tools/project_model/include/atlantis/tools/project_model/project_manifest.h`, `src/tools/project_model/src/project_manifest.cpp`
- `src/tools/project_cli/include/atlantis/tools/project_cli/project_cli.h`, `src/tools/project_cli/src/project_cli.cpp`
- `tests/asset_system/`, `tests/vulkan_backend/`, `tests/tools/`

## Sequencing & Dependencies

M1 (RHI/Vulkan) and M2 (AssetSystem/Runtime) land first so every downstream tool compiles against the final format enums and `.atex` v5 API. M3 (Cooker codecs + mips) builds on M2. M4 (`gltf_importer` + `project_cli`) builds on M3. M5 verifies the integrated stack end-to-end.

## Verification Checklist

- [ ] Unit tests: `.atex` v5 `Astc4x4` + multi-mip `Rgba8` round-trip & error cases (`tests/asset_system/`).
- [ ] Unit tests: `Astc4x4` Vulkan mapping, sub-block upload validation, and feature-gate refusal (`tests/vulkan_backend/`).
- [ ] Unit tests: Cooker mipmap generation (sRGB, normal renormalization, NPOT), BC7 & ASTC 4×4 encoding, non-4-aligned fallback, and `project_cli` platform target resolution (`tests/tools/`).
- [ ] Headless GPU integration test: PNG cooked to BC7 + full mips uploads and samples non-base mip on live Vulkan hardware.
- [ ] Vulkan Validation Layers clean (`0` errors) across new GPU tests and existing renderer suite.
- [ ] Existing image regression goldens unchanged (default standalone cooker keeps `rgba8`, `mips=off`).
- [ ] Android NDK cross-compile guard verified (encoders excluded when `ANDROID` is set; ASTC runtime code compiles cleanly).

## Rollback Plan

Revert the PR commit(s) cleanly. Because `.atex` v3/v4 readers and standalone cooker defaults remain unchanged, rolling back requires no migration of engine assets; downstream projects simply re-cook with `atlantis_project cook --clean`.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). Delta: Android GPU ASTC live sampling is verified on Android device/emulator or ASTC-capable Vulkan ICD when available; desktop CI verifies ASTC cooking, `.atex` v5 decoding, RHI validation, and clean `FormatFeaturesUnsupported` refusal.
