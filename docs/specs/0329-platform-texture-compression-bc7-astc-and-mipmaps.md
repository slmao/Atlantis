# Spec 0329: Platform-Targeted Texture Compression (BC7 Desktop / ASTC 4×4 Mobile & Apple) and Cook-Time Mipmap Generation

- **Status:** Approved
- **Author:** slmao (drafted with Antigravity)
- **Created:** 2026-12-27
- **Related Plan(s):** [Plan 0329](../plans/0329-platform-texture-compression-bc7-astc-and-mipmaps.md)
- **Approval:** slmao, 2026-12-27 (Joint Human Review approving Spec 0329, ADR 0363, and Plan 0329 for implementation)
- **Related ADR(s):** [ADR 0363](../adr/0363-platform-bc7-astc4x4-texture-compression-and-cook-time-mipmaps.md) (`Accepted`)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md). State each requirement once; link ADR rationale and map verification directly to requirements.

## Summary

Extends Atlantis's existing texture pipeline ([Spec 0038](0038-block-compressed-textures.md) BC7 passthrough, [Spec 0045](0045-mip-chain-passthrough.md) multi-mip `.atex` v3) with: (1) native `ASTC 4×4` (`Astc4x4Unorm` / `Astc4x4Srgb`) RHI, Vulkan Backend, `.atex` v5, and Runtime support; (2) cook-time CPU mipmap generation (sRGB-aware box filter + unit normal renormalization) and platform-targeted block compression in `atlantis_asset_cooker` — **BC7** for desktop targets (`win-x64`, `linux-x64`) and **ASTC 4×4** for mobile/Apple targets (`android-arm64`, future `macos-arm64` / `ios-arm64`); and (3) automatic per-target selection in `atlantis_project cook` / `publish` while keeping raw CLI invocations and existing engine goldens byte-identical by default.

## Motivation / Problem Statement

Live RenderDoc dissection of Tidefront V0.10 (`1904×990`) measured **582.47 MB** across 205 sampled 2D textures (**63.5% of total 916.91 MB VRAM**):
- **190 / 206 textures (586.59 MB)** cook as uncompressed `R8G8B8A8` because `atlantis_asset_cooker` only passes through pre-authored `.dds` BC7 files (Spec 0038 Non-Goal) and never compresses `.png`/`.jpg` or glTF-embedded images.
- **181 large textures ≥256 px (582.25 MB)** have **`mips = 1`** (no mipmaps), degrading texture-cache locality and distant foliage/terrain temporal stability because `cookTexture()` hardcodes `mipCount = 1` (Spec 0045 R6).
- **Android / Apple portability gap:** Spec 0038 explicitly deferred ASTC; desktop BC7 is unsupported on many mobile/Apple Vulkan GPUs, while `VulkanDevice::create()` (`src/vulkan_backend/src/vulkan_device.cpp:2502`) currently does not enable `VkPhysicalDeviceFeatures::textureCompressionBC` or `textureCompressionASTC_LDR`.

## Goals

- Compress `.png`/`.jpg` (standalone and glTF-embedded) at cook time to **BC7** for Windows/Linux targets and **ASTC 4×4** for Android/macOS/iOS targets (~4:1 base compression, ~3:1 including full mip chain).
- Generate full mip chains (`floor(log2(max(w,h))) + 1`) at cook time for both compressed (`Bc7`, `Astc4x4`) and uncompressed (`Rgba8`) textures with correct sRGB/linear filtering and optional normal-map renormalization.
- Add `SampledTextureFormat::Astc4x4Unorm` / `Astc4x4Srgb`, `TextureDataLayout::Astc4x4`, and `.atex` schema v5 without breaking existing v3 (`Rgba8`/`Bc7`) or v4 (`LookLutRgba16Float`) artifacts or existing engine image goldens.
- Enable `textureCompressionBC` and `textureCompressionASTC_LDR` conditionally in `VulkanDevice::create()` when reported by `vkGetPhysicalDeviceFeatures`, keeping VVL 100% clean.
- Keep all compression encoder dependencies strictly host-only inside `atlantis_asset_cooker` (zero runtime/Android library bloat).

## Non-Goals

- Runtime GPU/CPU compression, transcoding, or texture streaming/eviction.
- Non-4×4 ASTC block footprints (6×6, 8×8) or legacy BC1/BC3/BC4/BC5/BC6H formats.
- Transcoding pre-compressed BC7 `.dds` sources into ASTC (returns a recoverable cook error when targeting `astc4x4`).
- Cross-GLB content-hash texture deduplication (separate follow-up).
- Changing existing engine golden outputs (raw `atlantis_asset_cooker` defaults remain `rgba8`, `mips=off`).

## Requirements

### Functional

- **R1 — RHI & Vulkan ASTC 4×4 + Feature Enablement.**
  - Add `SampledTextureFormat::Astc4x4Unorm` and `SampledTextureFormat::Astc4x4Srgb` (`src/rhi/include/atlantis/rhi/types.h`).
  - Map to `VK_FORMAT_ASTC_4x4_UNORM_BLOCK` / `VK_FORMAT_ASTC_4x4_SRGB_BLOCK` (`sampled_texture_format_mapping.cpp`) with `ElementLayout{16, 4}` (`vulkan_sampled_texture.cpp`), reusing existing 4×4 block alignment and sub-block tail-mip upload validation.
  - In `VulkanDevice::create()`, query `vkGetPhysicalDeviceFeatures` and enable `textureCompressionBC` and `textureCompressionASTC_LDR` individually when supported; `createSampledTexture()` rejects BC7/ASTC formats with `SampledTextureCreateError::FormatFeaturesUnsupported` if the corresponding device feature was not enabled or format properties lack `SAMPLED_IMAGE | SAMPLED_IMAGE_FILTER_LINEAR | TRANSFER_DST`.
- **R2 — Asset System `.atex` v5 & Multi-Mip `Rgba8` / `Astc4x4`.**
  - Add `TextureDataLayout::Astc4x4` (`data_layout = 3`, `kAstc4x4TextureArtifactSchemaVersion = 5`, same 40-byte header; `textureMipLevels()` uses `4×4 / 16 B` block sizing identical to BC7; base mip must be 4-aligned). Keep v3 (`Rgba8`/`Bc7`) and v4 (`LookLutRgba16Float`) decoders intact.
  - Extend `texture_metadata.cpp` (`atlantis_texture_metadata_version: 4`) to serialize/parse `data_layout: astc4x4`.
  - Add `cookTextureRgba8WithMips()` (1..full mip chain) and `cookTextureAstc4x4()` in `cook_texture.h/.cpp`; existing `cookTexture()` retains exact single-mip behavior.
  - Extend `Runtime` (`material_realization.cpp::toSampledTextureFormat()`) to map `TextureDataLayout::Astc4x4` + `Unorm`/`Srgb` → `Astc4x4Unorm`/`Astc4x4Srgb`.
- **R3 — Cook-Time Mipmap Generation (`atlantis_asset_cooker`).**
  - Add `--generate-mips=on|off` (default `off` for standalone cooker backward compatibility) and `--texture-usage=color|normal|data` (default `color` for `srgb`, `data` for `unorm`).
  - Mip chain generation downsamples level `i` to `max(1, w_i >> 1) × max(1, h_i >> 1)` down to `1×1`:
    - `Srgb`: exact IEC 61966-2-1 sRGB→linear decode, 2×2 box filter (odd dimensions use 3-tap weighted average so edge energy is preserved), linear→sRGB encode.
    - `Unorm` (`data`): linear float 2×2/3-tap box average.
    - `Unorm` (`normal`): decode `[0,1]→[-1,1]`, average, renormalize XYZ to unit length (fallback `(0,0,1)` for zero-length), encode `[-1,1]→[0,1]`.
- **R4 — Cook-Time BC7 & ASTC 4×4 Encoding (`atlantis_asset_cooker`, host-only).**
  - Add `--texture-format=rgba8|bc7|astc4x4` (default `rgba8`) and `--target-platform=windows|linux|android|macos|ios` (when `--texture-format=auto`: `windows|linux` → `bc7`, `android|macos|ios` → `astc4x4`).
  - Encode every mip level (level 0..`mipCount-1`) independently into tightly packed 4×4×16 B blocks (`bc7enc_rdo` for BC7; `astcenc` `4x4` LDR/LDR-sRGB for ASTC 4×4) with deterministic settings (fixed thread-independent block iteration, perceptual weights for sRGB, uniform weights for `normal`/`data`).
  - **Non-4-aligned base dimensions:** when `--texture-format` is `bc7`, `astc4x4`, or `auto` and `(width % 4 != 0 || height % 4 != 0)` (or `width < 4 || height < 4`), log a warning and fall back cleanly to `Rgba8` (still honoring `--generate-mips`) rather than padding or aborting a project cook; explicit `--strict-compression` rejects with `NonAlignedDimensions`.
  - `.cube` LookLUTs always cook as `LookLutRgba16Float` (unaffected); `.dds` BC7 inputs pass through verbatim when targeting `rgba8`/`bc7`/`auto(windows|linux)` and fail loudly when targeting `astc4x4`.
- **R5 — `gltf_importer` & `project_cli` Platform Integration.**
  - `gltf_importer` records texture usage (`color`, `normal`, `data`) in `cook_manifest.txt` so embedded/external PNG/JPG normal maps automatically receive normal renormalization and linear compression.
  - `atlantis_project` (`cook`, `build`, `publish --target windows|linux|android|macos|ios`):
    - Reads optional `atlantis.project.json` fields `"textureCompression": "auto"|"bc7"|"astc4x4"|"none"` (default `"auto"`) and `"generateMipmaps": true|false` (default `true`).
    - Resolves target format strictly by target platform (`windows`/`linux` → `bc7`; `android`/`macos`/`ios` → `astc4x4`), forwards `--texture-format` and `--generate-mips` to `atlantis_asset_cooker` (both standalone textures and `cook-manifest`), and includes resolved format + mip setting in the incremental cook cache stamp so switching targets re-cooks cleanly into per-target cooked output (or invalidates stale cache).
    - Adds CLI override `--texture-format=auto|bc7|astc4x4|rgba8` and `--no-mipmaps` to `atlantis_project cook` / `publish`.

### Non-functional

- **Performance:** Multi-threaded per-block/per-level compression on host CPU; deterministic output across thread counts. Runtime zero-copy upload via existing single-staging multi-region path (Spec 0045); trilinear sampling (`mipFilter=Linear`, `maxLod=mipCount-1`) already wired in `material_realization.cpp:148-151`.
- **Memory:** ~75% base VRAM reduction (~67% with full mip chain) on RGBA8 PNG/JPG textures. Projected Tidefront V0.10 sampled texture VRAM: `582.5 MB` → `~195 MB` (~387 MB saved).
- **Portability:** Vulkan-only Phase 1 preserved. Desktop (Windows/Linux) receives BC7 only; Android/macOS/iOS targets receive ASTC 4×4 only; runtime queries real Vulkan device features and fails loudly (`FormatFeaturesUnsupported`) if mismatched.
- **Dependencies:** Two new **host-only (`NOT ANDROID`)** pinned `FetchContent` libraries in `atlantis_asset_cooker` only (`bc7enc_rdo`, `astc-encoder`). Zero change to Asset System, RHI, Vulkan Backend, Runtime, or Android NDK dependency graphs.

## Proposed Design

- **Dependency isolation ([ADR 0363](../adr/0363-platform-bc7-astc4x4-texture-compression-and-cook-time-mipmaps.md)):** Add `cmake/AtlantisTextureCodecs.cmake` (guarded `if(NOT ANDROID)`) fetching pinned source tarballs of `bc7enc_rdo` (MIT) and `ARM-software/astc-encoder` (Apache-2.0) with SHA-256 verification, linked solely into `atlantis_asset_cooker_lib`.
- **Shared 4×4 block math:** Rename/generalize `bc7BlockByteCount()` helper usage in `texture_artifact.cpp` to `block4x4ByteCount()` (keeping public `bc7BlockByteCount()` for ABI/source compatibility) shared by `Bc7` and `Astc4x4`.
- **Pipeline flow:** `stbi_load(RGBA8)` → `generateMipChain(rgba8, w, h, colorSpace, usage)` → `encodeBc7Chain(...)` or `encodeAstc4x4Chain(...)` or raw `Rgba8` chain → `cookTextureBc7()` / `cookTextureAstc4x4()` / `cookTextureRgba8WithMips()`.
- **Multi-target `project_cli` cache safety:** Key `.atlantis_cook_stamp` on `(targetPlatform, textureFormat, generateMipmaps)`; `publish --target android` cooks into an isolated Android cooked cache (e.g., `cooked-android/` or target-stamped staging dir) so desktop `cooked/` (BC7) and Android `cooked/` (ASTC 4×4) never clobber each other.

## Architectural Impact

Yes — extends RHI `SampledTextureFormat`, Vulkan device feature enablement, `.atex` v5 artifact schema, `atlantis_asset_cooker` host-only third-party dependencies, and `atlantis_project` target-platform texture selection. Recorded in [ADR 0363](../adr/0363-platform-bc7-astc4x4-texture-compression-and-cook-time-mipmaps.md).

## Alternatives Considered

- **Basis Universal / KTX2 supercompression with runtime transcoding:** Rejected — adds runtime transcode library & CPU/memory startup overhead into native Runtime & Android `.so`, violating Phase 1 zero-runtime-transcode simplicity (Spec 0038).
- **Shipping uncompressed RGBA8 on Android and BC7 only on Desktop:** Rejected — Android GPUs suffer severe memory bandwidth and VRAM limits (~3–4× larger textures without ASTC).
- **Compressing via external Python/CLI scripts per game project:** Rejected — fragments asset pipelines and prevents `atlantis_project publish --target android|windows` from working out of the box.

## Testing & Verification Plan

- **Unit tests (Asset System):** `.atex` v5 `Astc4x4` encode/decode round-trip (single-mip, full-mip, sub-block tail mips 2×2/1×1, non-4-aligned rejection, byte-size mismatch rejection, metadata v4 `astc4x4` round-trip); multi-mip `Rgba8` cook/decode round-trip; existing v3/v4 backward-compatibility tests untouched.
- **Unit tests (Cooker):** Mipmap generator tests (sRGB linearity preservation, normal-map unit length preservation, NPOT halving); deterministic BC7 and ASTC 4×4 cook tests (exact block byte sizes, non-4-aligned graceful fallback, strict rejection, `.dds` → `astc4x4` rejection).
- **Unit tests (RHI / Vulkan Backend):** `toVkFormat(Astc4x4*)`, `isValidSampledTextureCreateParams` / `isValidSampledTextureUploadRegion` for `Astc4x4*` (including 2×2/1×1 tail mips), feature-gate refusal (`FormatFeaturesUnsupported`) on GPUs lacking `textureCompressionASTC_LDR` (desktop GPUs validate refusal cleanly; ASTC-capable GPUs / SwiftShader / Android validate full upload + sampling).
- **GPU & VVL tests:** Multi-mip BC7 cooked-from-PNG GPU sampling test on Windows/Linux Vulkan with Vulkan Validation Layers clean (`0` errors); existing image regression goldens unchanged.
- **Project CLI & Tidefront E2E:** `atlantis_project cook` targeting `windows` produces BC7 + full mips; targeting `android` produces ASTC 4×4 + full mips; RenderDoc verification on Tidefront confirms `BC7` + `mips > 1` and >60% texture VRAM reduction.

## Risks & Open Questions

- **Cook latency on large projects (100+ textures):** Mitigated by fast encoder presets (`bc7enc` uber-level 1, `astcenc` `ASTCENC_PRE_MEDIUM`), multi-threaded encoding per texture/batch, and incremental cook caching (unchanged textures skip re-encoding).
- **Desktop GPUs without ASTC hardware:** Most desktop NVIDIA/AMD GPUs do not expose `textureCompressionASTC_LDR`. Desktop tests verify ASTC cook output structure, `.atex` v5 decode, RHI validation, and clean `FormatFeaturesUnsupported` refusal; live GPU ASTC sampling runs on ASTC-capable hardware (Android arm64 / Apple / Intel Gen9+ / Lavapipe).
- **Normal map quality under BC7/ASTC:** Both BC7 (Mode 6/4/5) and ASTC 4×4 achieve >40 dB PSNR on RGB/RG normal maps when channel weights are uniform; validate visually on Tidefront brick/concrete normal maps.

## Out of Scope / Future Work

- Cross-GLB texture content-hash deduplication in `gltf_importer` / `project_cli`.
- Per-texture compression overrides (e.g., lossless UI/LUT tags in sidecar import settings).
- BC7 `.dds` → ASTC 4×4 offline transcoding for pre-compressed legacy DDS packs.
