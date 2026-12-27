# ADR 0363: Platform-Targeted BC7/ASTC 4×4 Texture Compression and Host-Only Cook-Time Encoders

- **Status:** Accepted
- **Date:** 2026-12-27
- **Deciders:** slmao
- **Acceptance:** slmao, 2026-12-27 (Joint Human Review alongside Spec 0329 and Plan 0329)
- **Related Spec:** [Spec 0329](../specs/0329-platform-texture-compression-bc7-astc-and-mipmaps.md)

## Context

Atlantis already supports GPU-native `BC7` (`SampledTextureFormat::Bc7Unorm`/`Bc7Srgb`, `.atex` v3) and full mip-chain upload/trilinear sampling (Specs 0038 & 0045), but only for pre-compressed `.dds` inputs. All `.png`/`.jpg` textures and glTF-embedded images cook as uncompressed single-mip `RGBA8`, consuming 582 MB VRAM (63.5% of frame VRAM) in Tidefront V0.10 with `mips=1`. Furthermore, Atlantis targets Windows (`win-x64`), Linux (`linux-x64`), Android (`arm64-v8a`), and future Apple (`macOS`/`iOS`) platforms whose GPUs split cleanly between desktop BCn and mobile/Apple ASTC.

## Decision

1. **Platform Format Split (Strict):**
   - **Windows (`win-x64`) & Linux (`linux-x64`)** → **BC7** (`VK_FORMAT_BC7_UNORM_BLOCK` / `VK_FORMAT_BC7_SRGB_BLOCK`, 4×4, 16 B/block).
   - **Android (`arm64-v8a`), macOS, & iOS** → **ASTC 4×4** (`VK_FORMAT_ASTC_4x4_UNORM_BLOCK` / `VK_FORMAT_ASTC_4x4_SRGB_BLOCK`, 4×4, 16 B/block).
   - Single-mip/non-4-aligned or explicitly opted-out textures fall back cleanly to `Rgba8`.
2. **RHI, `.atex` v5, and Vulkan Feature Enablement:**
   - Extend `SampledTextureFormat` with `Astc4x4Unorm` / `Astc4x4Srgb` and `TextureDataLayout` with `Astc4x4` (`data_layout = 3`, `.atex` schema v5 via `kAstc4x4TextureArtifactSchemaVersion = 5`, keeping v3 `Rgba8`/`Bc7` and v4 `LookLutRgba16Float` untouched).
   - `VulkanDevice::create()` queries `vkGetPhysicalDeviceFeatures` and conditionally enables `textureCompressionBC` and `textureCompressionASTC_LDR` when supported; `createSampledTexture()` enforces the enabled feature flag before image creation.
3. **Host-Only Cook-Time Encoders & Deterministic Mipmaps:**
   - Generate full mip chains (sRGB-aware box filter + optional normal renormalization) and compress at cook time exclusively inside `atlantis_asset_cooker` (`if(NOT ANDROID)`), using pinned `FetchContent` source tarballs with SHA-256 hashes:
     - `bc7enc_rdo` (MIT) for BC7.
     - `ARM-software/astc-encoder` (`astcenc`, Apache-2.0) for ASTC 4×4.
   - Neither encoder is ever linked into `atlantis_asset_system`, `atlantis_rhi`, `atlantis_vulkan_backend`, `atlantis_runtime`, or Android binaries.
4. **Backward-Compatible Defaults:**
   - Direct `atlantis_asset_cooker` invocations default to `--texture-format=rgba8 --generate-mips=off` (preserving 100% of existing engine tests and goldens byte-identically).
   - `atlantis_project` (`cook`/`build`/`publish`) defaults to `"textureCompression": "auto"` + `"generateMipmaps": true` and isolates target-specific cooked outputs so desktop BC7 and Android ASTC artifacts never overwrite each other.

## Consequences

### Positive

- Cuts sampled texture VRAM by ~67% (including full mip chains) while eliminating distant texture aliasing via trilinear mipmapping.
- Zero runtime transcoding cost, zero native runtime/Android binary size increase, and full VVL compliance via explicit Vulkan feature enablement.
- Reuses existing 4×4×16 B block math, `.atex` header layout, single-staging multi-region upload, and material trilinear sampler wiring.

### Negative / Trade-offs

- Adds two pinned host-only C/C++ build dependencies to `atlantis_asset_cooker` and increases clean-cook CPU time (mitigated by incremental cook caching and multi-threaded encoding).
- Cross-platform publishing requires target-specific cooked packs (BC7 pack for Windows/Linux, ASTC pack for Android/Apple) rather than one universal `.atex` payload.

## Alternatives Considered

- **Basis Universal / KTX2 runtime transcoding:** Rejected — adds runtime transcoder code/RAM overhead to native Runtime and Android builds.
- **Custom in-house BC7/ASTC encoder:** Rejected — high maintenance and inferior perceptual/normal-map PSNR compared to reference `bc7enc_rdo` and ARM `astc-encoder`.
- **Bumping all `.atex` files to v5 (dropping v3 reader):** Rejected — would needlessly break existing cooked v3/v4 caches; `kLookLutTextureArtifactSchemaVersion = 4` already established additive schema versioning alongside v3.
