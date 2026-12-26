# ADR 0352: Executable-Private `.avfx.textures` Preview Sidecar & Incremental VFX Texture Cache Stamp

- **Status:** Accepted
- **Date:** 2026-12-26
- **Author:** AI Agent (directed by slmao)
- **Related Spec:** [Spec 0318](../specs/0318-vfx-texture-preview-and-incremental-stamp.md)
- **Related Plan:** [Plan 0318](../plans/0318-vfx-texture-preview-and-incremental-stamp.md)
- **Extends:** [ADR 0329](0329-vfx-subemitters-scene-lighting-fog-and-live-preview.md), [ADR 0332](0332-vfx-indirect-compaction-hot-reload-and-v1-release-acceptance.md), [ADR 0344](0344-vfx-dependency-manifest-sdk-tool-and-publish-isolation.md), [ADR 0350](0350-vfx-runtime-texture-slot-rebinding-and-package-staging.md)

## Context

Spec 0316 / ADR 0350 closed the packaged runtime VFX texture pipeline (`atlantis.vfx_package/1` + `Atlantis.Engine.VfxPackageLoader`), leaving two preview and build-iteration architectural questions:

1. **How `VfxRuntimePreviewLauncher` (C#) hands decoded project `.png`/`.atex` textures to native `atlantis_runtime --vfx-preview` (C++) during both one-shot capture and 250 ms live hot-reload without racing or bumping `.avfx` v5 / C ABI.**
2. **How `atlantis_project build` detects edits to project VFX textures without thrashing VFX packaging when unrelated UI PNG assets change.**

## Decisions

### D1 — Single Atomic Sibling Binary Sidecar (`<avfxPath>.textures`, Magic `"ATLVFXT\0"`, v1) Owned Executable-Privately by `atlantis_runtime`
- Rather than embedding pixels in `.avfx` (which would break `.avfx` v5), adding PNG decoding into `atlantis_runtime --vfx-preview`, or adding new `--vfx-textures` CLI flags, `VfxRuntimePreviewLauncher` decodes bound `.png` / `.atex` (v3 `Rgba8`) assets via `VfxTextureCodec.TryDecodeRgba8`, writes a single compact little-endian RGBA8 bundle to `<avfxPath>.textures` atomically FIRST, and then atomically moves `<avfxPath>` into place SECOND.
- Executable-private `src/runtime/vfx_preview_textures.{h,cpp}` (compiled into `atlantis_runtime` and `atlantis_runtime_tests`, never into `atlantis_runtime_host`, matching `cli.cpp` / `asset_host.cpp`) automatically checks for `<avfxPath>.textures`, validates all bounds with 64-bit arithmetic, uploads RGBA8 textures to `VfxHost::registerTextureRgba8`, patches matching `textureSlotIndex` fields on the decoded `asset_system::VfxProgram`, swaps old texture handles atomically after `reloadProgram` succeeds (rolling back new handles on error), and releases all GPU textures on shutdown (`VVL=0`).
- When `<avfxPath>.textures` is absent, `--vfx-preview` behaves identically to before (100% backward compatible).

### D2 — Scoped VFX Texture Coverage in `project_cli` Incremental Cache Stamp (`vfx_stamp_v2`)
- Bump `computeVfxCacheStamp()` in `src/tools/project_cli/src/project_cli.cpp` from `vfx_stamp_v1` to `vfx_stamp_v2` and append sorted `vfx_tex=<relative>|<fileStampToken>` lines for every `.png` and `.atex` under `assets/vfx/`, `assets/textures/`, `content/vfx/`, and `content/textures/`.
- Explicitly excludes `assets/ui/` (fonts/UI sprites) so UI asset edits do not unnecessarily rebuild `cooked/vfx_package/`.

## Consequences

- **Positive:**
  - Zero RHI, Vulkan Backend, RenderGraph, Slang shader, C ABI, `atlantis_runtime_host` public API, `.avfx` v5 binary format, `Atlantis.Engine`, or NuGet changes.
  - Race-free live hot-reload of textures, sampler modes, and Flipbook parameters from VFX Studio directly into running `atlantis_runtime --vfx-preview` windows.
  - True incremental invalidation on `.png`/`.atex` edits in `atlantis_project build` without false UI cache thrashing.
- **Trade-offs / Mitigations:**
  - `<avfxPath>.textures` stores uncompressed RGBA8 bytes in temp preview storage (not shipped in published bundles); bounded to `<= 63` textures and `<= 2048×2048` per texture (`VfxHost::kMaxTextureDim`) and validated strictly before allocation.

## Alternatives Considered

1. **Add PNG decoding (`stb_image`) + JSON manifest parsing inside `atlantis_runtime/main.cpp`:** Rejected — duplicates `.png`/`.atex` decoding and catalog path resolution already implemented and tested in `Atlantis.Vfx.Authoring.VfxTextureCodec`, and introduces multi-file torn-read races during 250 ms hot-reload.
2. **Require `Atlantis.Vfx.Cli preview-vulkan` to build a full `atlantis.vfx_package/1` and launch a C# `GameHost` wrapper:** Rejected — breaks fast zero-build interactive preview and existing `atlantis_runtime --vfx-preview` 250 ms file-watch hot-reload workflow.
3. **Stamp every `.png` under `assets/` in `computeVfxCacheStamp()`:** Rejected — causes unnecessary VFX rebuilds whenever UI font pages or UI PNG sprites change.
