# Spec 0318: VFX Live Textured Preview (`--vfx-preview` Sidecar & Hot-Reload Sync), Studio Viewport Sprite/Flipbook Sampling & Incremental `project_cli` Cache Stamp

- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Date:** 2026-12-26
- **Related Plan(s):** [Plan 0318](../plans/0318-vfx-texture-preview-and-incremental-stamp.md)
- **Related Spec(s):** [Spec 0293](0293-vfx-v1-f3-subemitters-lighting-fog-and-live-preview.md), [Spec 0296](0296-vfx-v1-f6-indirect-hotreload-golden-and-release-acceptance.md), [Spec 0302](0302-vfx-v1r2-runtime-gpu-lifecycle.md), [Spec 0304](0304-vfx-editor-studio-visual-redesign.md), [Spec 0310](0310-vfx-project-packaging-release-check-and-publish-integration.md), [Spec 0314](0314-vfx-scene-editor-coediting-and-vfx-emitter-component.md), [Spec 0316](0316-vfx-texture-atlas-and-material-texture-pipeline.md)
- **Related ADR(s):** [ADR 0352](../adr/0352-vfx-preview-texture-sidecar-and-incremental-cache-stamp.md) (Accepted; extends ADR 0329, ADR 0332, ADR 0344, ADR 0350)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Problem Statement

After Spec 0316 (`PR #732`), packaged VFX bundles (`atlantis.vfx_package/1`) and `Atlantis.Engine.VfxPackageLoader` support end-to-end `.png`/`.atex` project textures, Flipbook animation, Soft Particles, and Soft Ribbons at runtime. However, three artist-iteration gaps remain during interactive authoring and incremental builds:

1. **Standalone Vulkan preview & live hot-reload ignore authored project textures:** `VfxRuntimePreviewLauncher.WritePreviewAvfx` / `LaunchPreview` (`Atlantis.Vfx.Cli preview-vulkan`, Studio **"Vulkan Preview"**, Studio **"Auto Hot-Reload"**, and Scene Inspector **"Vulkan Preview"**) compile a single `.avfx` with `textureSlotIndex == 0` and do not upload bound `textureAssetPath`/`textureAssetGuid` textures into `atlantis_runtime --vfx-preview`, causing textured Flipbook/Ribbon effects to render as flat 1×1 white boxes in preview.
2. **VFX Studio 3D viewport renders untextured procedural circles for textured emitters:** `VfxViewportPanel` projects simulated particles as solid/radial ellipses even when an emitter binds a project `.png` or `.atex` texture and configures Flipbook `Cols × Rows / FPS / Blend`, forcing artists to launch external Vulkan preview to verify sprite silhouettes and frame progression.
3. **Incremental `atlantis_project build` cache stamp misses VFX texture edits:** `computeVfxCacheStamp()` in `src/tools/project_cli/src/project_cli.cpp` only stamps `*.vfx.json` and `assets/asset_catalog.txt`. Modifying or replacing a `.png` or `.atex` under `assets/vfx/` or `assets/textures/` without editing `.vfx.json` leaves `.atlantis_vfx_stamp` falsely fresh and serves stale staged textures in `cooked/vfx_package/textures/`.

## Goals

1. **G1 — Atomic Preview Texture Sidecar & Live Hot-Reload Sync (`Atlantis.Vfx.Authoring`, `Atlantis.Vfx.Cli`, `atlantis_runtime`):** Extend `VfxRuntimePreviewLauncher` to resolve bound `.png`/`.atex` textures (from project root / catalog / active document path), assign deterministic logical slots `1..63` on the compiled preview `.avfx`, and atomically stage an executable-private sibling sidecar `<name>.avfx.textures` **before** atomically replacing `<name>.avfx`. Extend executable-private `atlantis_runtime --vfx-preview` (both `--vfx-capture-dir` and interactive 250 ms hot-reload loop) to load/validate `<name>.avfx.textures`, upload RGBA8 textures to `VfxHost`, rebind emitter `textureSlotIndex` fields on the decoded `VfxProgram`, swap textures atomically on hot-reload (rolling back on error), release all GPU textures on shutdown (`VVL=0`), and report `uploadedTextures` in `vfx_preview_report.json`.
2. **G2 — Real Texture & Flipbook Frame Rendering in VFX Studio 3D Viewport (`Atlantis.Vfx.Authoring` + `Atlantis.Editor`):** Expose `NormalizedAge` and `AgeSeconds` on `VfxSimulatedParticle` (`VfxCpuSimulator`) matching C++ `vfx_evaluator.cpp` Flipbook evaluation (`flipbookFps` / `flipbookBlend`), and render textured Billboard/StretchedBillboard/Ribbon emitters in `VfxViewportPanel` using real decoded `.png`/`.atex` RGBA8 sprite cells (with particle RGB tinting, Flipbook frame selection & temporal cross-fade, procedural mask multiplication when `ProceduralShape != Texture`, `NearestFilter` vs `Linear` interpolation, rotation, and bounded disposable `WriteableBitmap` caching).
3. **G3 — Incremental VFX Texture Cache Invalidation in `project_cli` (`src/tools/project_cli/`):** Extend `computeVfxCacheStamp()` (bumped to `vfx_stamp_v2`) to include `.png` and `.atex` files under `assets/vfx/` and `assets/textures/` (and `content/` equivalents), while keeping unrelated UI font/image PNGs (e.g. `assets/ui/**`) out of the VFX cache key so UI edits do not thrash VFX builds.

## Non-Goals

- **Zero RHI, Vulkan Backend, RenderGraph, Slang Shader, C ABI (`atlantis_runtime_capi`), `atlantis_runtime_host` public API, `.avfx` v5 binary format, `Atlantis.Engine`, or NuGet package changes.**
- **Zero new CLI flags required for `atlantis_runtime --vfx-preview`:** `<name>.avfx.textures` is discovered automatically beside `<name>.avfx` when present (preserving 100% compatibility with existing `--vfx-preview <file.avfx>` invocations).
- **No GPU shader rendering inside Avalonia `VfxViewportPanel`:** Studio viewport remains a deterministic CPU-projected Avalonia preview backed by decoded RGBA8 tiles; exact HDR/Bloom/Soft-Depth-Fade Vulkan fidelity continues to use one-click live Vulkan preview (`atlantis_runtime --vfx-preview`).
- **No BC7 `.atex` decoding in preview:** Continues Spec 0316's rule rejecting BC7/LookLUT `.atex` cleanly with `UnsupportedAtexDataLayout`.
- **No MCP VFX tool wiring in this spec** (tracked separately as the follow-up Milestone 2).

## Requirements

### R1 — Atomic `.avfx.textures` Preview Sidecar & Authoring Wiring (`Atlantis.Vfx.Authoring`, `Atlantis.Vfx.Cli`, `Atlantis.Editor.Model`, `Atlantis.Editor`)
1. Binary preview texture sidecar format (`<avfxPath>.textures`, version 1, little-endian, executable-private between `VfxRuntimePreviewLauncher` and `atlantis_runtime --vfx-preview`):
   - Header (`16 B`): `8 B` magic `"ATLVFXT\0"`, `uint32 version == 1`, `uint32 entryCount` (`0..63`).
   - Per entry (`16 B` header + `width * height * 4` B tightly packed RGBA8 pixels):
     - `uint32 logicalSlot` (`1..63`, strictly unique)
     - `uint32 width` (`1..2048`)
     - `uint32 height` (`1..2048`)
     - `uint32 flags` (`bit 0`: `1` = `nearestFilter`, `0` = linear; upper bits `0`)
     - `byte[width * height * 4]` RGBA8 pixels.
2. `VfxRuntimePreviewLauncher.WritePreviewAvfx(doc, outputDir, projectRoot = null, catalogPath = null)` (backward-compatible default parameters):
   - Resolves every emitter's `TextureAssetPath` or `TextureAssetGuid` (checking `projectRoot`, `catalogPath`, and `VfxPackageBuilder`'s safe relative path / catalog texture resolution rules), decodes `.png` or `.atex` v3 `Rgba8` via `VfxTextureCodec.TryDecodeRgba8`, deduplicates by `(sha256, nearestFilter)`, assigns canonical logical slots `1..63` (skipping legacy manual raw slots) on an in-memory clone of `doc`, and compiles the clone to `.avfx` v5.
   - Ordering guarantee for race-free hot-reload: writes `<avfxPath>.textures` atomically FIRST (or deletes any stale `<avfxPath>.textures` when the draft references zero project textures), THEN writes `<avfxPath>` atomically SECOND!
   - Fails cleanly (without overwriting the previous valid `.avfx`) if a referenced texture is missing, corrupt, exceeds `2048×2048`, or uses unsupported `.atex` BC7 layout.
3. Wire `projectRoot` and `catalogPath` through:
   - `VfxRuntimePreviewLauncher.WriteHotReloadAvfx(...)` and `LaunchPreview(...)`
   - `Atlantis.Vfx.Cli` `preview-vulkan` (infers project root from `--dir` or `--file` ancestor containing `assets/` / `atlantis.project.json`, passes `--catalog`)
   - `VfxEditorWorkspaceModel` (`PrepareVulkanPreviewAvfx`, `LaunchLiveVulkanPreview`, `ExportHotReloadAvfx`, `MaybeAutoHotReload` passing `_projectRoot` / inferred root from `ActiveDocumentPath` and `_loadedCatalogPath`)
   - `MainWindow.VfxCoediting.cs` (Scene Inspector **"Vulkan Preview"** action passing `manifest.ProjectRoot` and `manifest.CatalogSourcePath`).

### R2 — Executable-Private Texture Sidecar Loading & Hot-Reload Swap in `atlantis_runtime --vfx-preview` (`src/runtime/`)
1. Add executable-private `src/runtime/vfx_preview_textures.h` + `src/runtime/vfx_preview_textures.cpp` (compiled into `atlantis_runtime` and `atlantis_runtime_tests`, NOT added to `atlantis_runtime_host`, matching `cli.cpp` / `asset_host.cpp` precedent):
   - `parseVfxPreviewTextureSidecar(std::span<const std::byte> bytes)` validates magic `"ATLVFXT\0"`, `version == 1`, `entryCount <= 63`, unique `logicalSlot in 1..63`, `width/height in 1..2048`, reserved `flags` bits `== 0`, and exact total size using 64-bit arithmetic (`no overflow`, `no trailing bytes`).
   - `uploadAndRebindPreviewTextures(VfxHost& host, const fs::path& avfxPath, asset_system::VfxProgram& program, std::vector<std::uint32_t>& outUploadedHandles)`:
     - If `<avfxPath>.textures` does not exist, succeeds cleanly with 0 uploaded textures (100% backward compatible with raw `.avfx` files).
     - Otherwise reads & parses `<avfxPath>.textures`, uploads every entry via `host.registerTextureRgba8(w, h, pixels, nearestFilter)`, patches matching `em.textureSlotIndex` values in `program.emitters` to the live generational handle, and rolls back all uploaded handles on any parse/upload error.
2. Update `src/runtime/main.cpp` `--vfx-preview` block:
   - Initial load: calls `uploadAndRebindPreviewTextures` on decoded `VfxProgram`, then registers via `app.vfxHost().registerProgram(std::move(program))`; rolls back uploaded textures if registration or spawn fails.
   - Capture mode (`--vfx-capture-dir`): emits additive `"uploadedTextures": <count>` in `vfx_preview_report.json` (`atlantis.vfx_preview_report/1`), and releases program FIRST then all `previewTextureHandles` on shutdown (`VVL=0`).
   - Interactive hot-reload loop (250 ms poll): decodes new `.avfx`, calls `uploadAndRebindPreviewTextures` into a temporary handle list, atomically calls `app.vfxHost().reloadProgram(*programHandle, std::move(newProgram))`, and ONLY on success releases the previous generation's `previewTextureHandles` (on any failure, releases the newly uploaded handles and retains the last valid program + textures untouched!). Releases program then all textures cleanly on exit (`VVL=0`).

### R3 — Real Texture & Flipbook Frame Sampling in Studio 3D Viewport (`Atlantis.Vfx.Authoring`, `Atlantis.Editor`)
1. Extend `VfxSimulatedParticle` (`VfxCpuSimulator.cs`) with two backward-compatible trailing default properties: `float NormalizedAge = 0.0f` and `float AgeSeconds = 0.0f`, populated during `BuildSnapshot` (`u` and `age / (float)Math.Max(1u, doc.TickHz)`).
2. Add pure-managed Flipbook frame helper (`VfxCpuSimulator.EvaluateFlipbookFrame(VfxEmitterModel em, float normalizedAge, float ageSeconds)`) returning `(int Frame0, int Frame1, float BlendFactor)` matching C++ `vfx_evaluator.cpp:1345-1363` bit-for-bit.
3. Update `VfxViewportPanel.cs`:
   - Maintain a bounded, disposable sprite cache (`<= 128` `WriteableBitmap` entries, disposed cleanly on `DetachedFromVisualTree` and LRU eviction) backed by decoded `.png`/`.atex` RGBA8 atlases (keyed by canonical path + size + mtime) resolved via `_model.ResolveEmitterTextureFilePath(em)`.
   - When `!_model.ShowOverdraw` and an emitter has a valid decoded texture:
     - For `Billboard` / `StretchedBillboard`: rasterize the exact `(Frame0, Frame1, BlendFactor)` cell (downsampled once per atlas load to `<= 64×64` per cell), apply particle RGB tinting, Flipbook cross-fade, and optional procedural shape mask (`SoftRadialGlow`/`SparkStreak`/`SoftSmokePuff` when `ProceduralShape != Texture`), render via Avalonia `Image` with particle `Opacity`, `RotateTransform`, and `BitmapInterpolationMode` (`NearestNeighbor` when `TextureNearestFilter`, else `HighQuality`).
     - For `Ribbon`: connect ordered live ribbon points into textured/tinted segments using the bound texture's sampled vertical color/alpha profile (falling back gracefully when untextured).
   - Display a concise `[TEX N]` HUD pill in the viewport header whenever the active document uses bound project textures.

### R4 — Incremental VFX Texture Cache Invalidation (`src/tools/project_cli/`)
1. Update `computeVfxCacheStamp()` in `src/tools/project_cli/src/project_cli.cpp`:
   - Bump stamp header to `"vfx_stamp_v2\n"`.
   - Include deterministic sorted `vfx_tex=<relative>|<fileStampToken>\n` entries for every `.png` and `.atex` file inside `assets/vfx/`, `assets/textures/`, `content/vfx/`, or `content/textures/` (case-insensitive extensions; excludes unrelated `assets/ui/**` PNGs so UI edits do not invalidate VFX cache).
2. Add Catch2 unit tests in `tests/tools/project_cli/project_cli_tests.cpp` verifying `.png` / `.atex` cache invalidation, unrelated `assets/ui/*.png` non-invalidation, and publish leak-guard acceptance of `cooked/vfx_package/textures/*.{png,atex}`.

## Architectural Impact

**Yes** — defines the executable-private binary preview texture sidecar contract (`<avfxPath>.textures`, magic `"ATLVFXT\0"`, v1) between `Atlantis.Vfx.Authoring.VfxRuntimePreviewLauncher` and `atlantis_runtime --vfx-preview`, and bumps `project_cli`'s internal VFX incremental cache stamp (`vfx_stamp_v1 -> vfx_stamp_v2`). Recorded in [ADR 0352](../adr/0352-vfx-preview-texture-sidecar-and-incremental-cache-stamp.md). Zero RHI, Vulkan Backend, RenderGraph, Slang shader, C ABI, `atlantis_runtime_host` public API, `.avfx` v5 binary format, `Atlantis.Engine`, or NuGet changes.

## Risks & Mitigations

- **Hot-reload race between `.avfx` and `.avfx.textures`:** *Mitigation:* Always atomically commit `<avfxPath>.textures` (via temp-file rename) BEFORE atomically renaming `<avfxPath>`, so `atlantis_runtime`'s 250 ms watcher only observes the new `.avfx` once the matching sidecar is already committed; if sidecar parse/upload fails, `atlantis_runtime` rolls back new handles and retains the last-good program + textures.
- **Avalonia `WriteableBitmap` memory churn in `VfxViewportPanel` during 60 Hz playback:** *Mitigation:* Downsample atlas cells once per file mtime (`<= 64×64` per cell), quantize tint buckets (`5-bit` RGB, `4-bit` blend), cap cached `WriteableBitmap`s to a bounded LRU (`<= 128`), and dispose evicted bitmaps + clear all bitmaps on `DetachedFromVisualTree`.
- **Unrelated UI PNG edits thrashing `atlantis_project build` VFX cache:** *Mitigation:* Scope `computeVfxCacheStamp` texture scanning strictly to `assets/vfx/`, `assets/textures/`, `content/vfx/`, and `content/textures/` (never `assets/ui/`).
