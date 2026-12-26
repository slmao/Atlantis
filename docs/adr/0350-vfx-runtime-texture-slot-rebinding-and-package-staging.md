# ADR 0350: Runtime `.avfx` v5 Logical-Slot-to-Generational-Handle Rebinding & Self-Contained Package Texture Staging

- **Status:** Accepted
- **Date:** 2026-12-26
- **Author:** AI Agent (directed by slmao)
- **Related Spec:** [Spec 0316](../specs/0316-vfx-texture-atlas-and-material-texture-pipeline.md)
- **Related Plan:** [Plan 0316](../plans/0316-vfx-texture-atlas-and-material-texture-pipeline.md)
- **Extends:** [ADR 0322](0322-vfx-f2-soft-particles-flipbook-ribbons.md), [ADR 0327](0327-vfx-f5-gpu-compute-mesh-assets-and-coauthoring.md), [ADR 0344](0344-vfx-dependency-manifest-sdk-tool-and-publish-isolation.md), [ADR 0346](0346-vfx-zero-authoring-runtime-package-loader-and-sample-integration.md)

## Context

`VfxHost` (`src/runtime/src/vfx_host.cpp`) and all 6 VFX Slang shaders already upload RGBA8 sprite/atlas textures (`registerTextureRgba8`), lazily stage them to Vulkan `SampledTexture` objects, bind linear or nearest samplers, sample Flipbook sub-rectangles with smooth temporal cross-fade, and release textures cleanly (`releaseTexture`).

However, two architectural mismatches prevented project textures from working end-to-end without breaking `.avfx` v5 or C++ ABIs:

1. **Static slot IDs vs. opaque generational handles:** Compiled `.avfx` v5 emitter blocks store a 4-byte `uint32 textureSlotIndex`, whereas `VfxHost::registerTextureRgba8` returns a runtime-allocated opaque generational handle (`encodeHandle(index, generation)` where `generation >= 1`). Static small integers (`1, 2, ...`) fail `VfxHost::isValidTextureHandle` and fall back to built-in 1×1 white.
2. **Self-contained publish isolation for textures:** A published `cooked/vfx_package/` bundle must run after the authoring project directory is deleted (`ADR 0344` / `ADR 0346`). Referencing raw project source paths at runtime would violate publish isolation and break relocated builds.

## Decisions

### D1 — Stage Verified `.png` / `.atex` (v3 RGBA8) Textures Inside `cooked/vfx_package/textures/` with Deterministic Logical Slots (`1..63`)
- `VfxEmitterModel` gains backward-compatible optional authoring references: `textureAssetPath` (project-relative `.png` or `.atex`), `textureAssetGuid` (catalog `type=texture` canonical GUID), and `textureNearestFilter` (`bool`). Existing texture-less `.vfx.json` files remain byte-identical.
- During `VfxPackageBuilder.BuildPackage`, all referenced `.png` (8-bit Gray/RGB/GA/RGBA) and `.atex` (schema v3 `TextureDataLayout::Rgba8`) assets are validated (header, pixel integrity, Desktop `<= 2048` / Mobile `<= 1024` & `<= 16 MiB` VRAM budgets, Flipbook divisibility warning), deduplicated by `(sha256, nearestFilter)`, assigned deterministic canonical logical slots `1..63`, compiled into `.avfx` emitter `textureSlotIndex` fields on an in-memory clone, and copied atomically to `<packageOut>/textures/tex_<slot:D2>_<sha8>.<ext>`.
- Additive `"textures"` metadata is recorded in `vfx_package.manifest.json` (`atlantis.vfx_package/1`) and `vfx_dependencies.json` (`atlantis.vfx_dependencies/1`), and hashed into `DependencyDigest` whenever non-empty (preserving the exact Spec 0310/0312 digest for packages with zero staged textures).

### D2 — Preserve `.avfx` v5 & Zero C++ ABI Changes via In-Memory Logical-Slot Rebinding in `VfxPackageLoader`
- Rather than bumping `.avfx` to v6 or adding a new C ABI texture-remapping table to `atlantis_runtime_capi`, pure-runtime `Atlantis.Engine.VfxPackageLoader.LoadAndRegister`:
  1. Verifies path containment, size, and SHA-256 of each staged texture in `manifest.Textures`.
  2. Decodes `.png` (reusing existing zero-NuGet `UiPngDecoder.TryDecodeRgba8`) or `.atex` schema v3 `Rgba8` (Level 0 directly at offset 40) via `VfxTextureDecoder` and uploads via `IVfxView.UploadTextureRgba8(..., nearestFilter)`.
  3. Verifies each `.avfx` v5 artifact's size, header, and SHA-256 on disk, then runs a bounds-checked in-memory `.avfx` v5 walker (`RebindAvfxTextureSlots`) that patches each emitter's 4-byte `textureSlotIndex` from logical slot `1..63` to the live generational `VfxTextureHandle.Value` before calling `IVfxView.RegisterProgramAvfx(reboundBytes)`.
  4. Rolls back **both** registered programs and uploaded textures on any partial failure, and releases all programs before all textures idempotently in `LoadedVfxPackage.Dispose()`.
- Because `SceneVfxEmitterHost` (Spec 0314) consumes `LoadedVfxPackage`, declarative scene `VfxEmitter` components inherit textured Flipbook, Soft Particle, and Soft Ribbon rendering automatically.

### D3 — Strict Module Boundary for Pure-Managed Texture Decoding
- `Atlantis.Engine` continues to have zero reference to `Atlantis.Vfx.Authoring` (ADR 0346) and zero new NuGet packages.
- `Atlantis.Vfx.Authoring` provides its own small zero-NuGet `VfxTextureCodec` (`.png` + `.atex` v3 `Rgba8` inspection & RGBA8 decoding for packaging validation and VFX Studio `WriteableBitmap` thumbnail previews), while `Atlantis.Engine` provides `VfxTextureDecoder` reusing `UiPngDecoder` + `.atex` v3 Level 0 extraction.

## Consequences

- **Positive:**
  - Zero C++, Vulkan, shader, RHI, C ABI, `.avfx` v5, `Atlantis.Engine.csproj`, or NuGet changes.
  - All 6 existing VFX shaders (`vfx_particle`, `vfx_particle_soft`, `vfx_ribbon`, `vfx_ribbon_soft`, `vfx_mesh`, `vfx_gpu_particle`) gain real project texture support immediately across standalone games, `RuinsAdventure`, and `SceneVfxEmitterHost`.
  - Published `cooked/vfx_package/` bundles remain 100% self-contained, SHA-256 tamper-checked, and relocatable after deleting source projects.
  - Full transactional rollback and deterministic `Dispose()` prevent GPU texture handle leaks across reloads and scene transitions.
- **Trade-offs / Mitigations:**
  - `.atex` files cooked with BC7 (`dataLayout == 1`) are not accepted by `VfxHost::registerTextureRgba8`; `VfxTextureCodec` / `VfxTextureDecoder` fail explicitly with `UnsupportedAtexDataLayout` and clear remediation hints rather than silently falling back to 1×1 white.
  - `VfxAvfxTextureSlotRebinder` depends on the frozen `.avfx` v5 emitter binary layout (`+480` bytes after `emitter.id`); mitigated by asserting `avfxVersion == 5`, exact stream end `pos == bytes.Length`, and cross-layer unit + live C++ `VfxHost` Vulkan tests.

## Alternatives Considered

1. **Bump `.avfx` to v6 embedding texture GUIDs and resolve `.atex` inside C++ `VfxHost`:** Rejected — requires C++ `asset_system`, `runtime`, `VfxHost`, C ABI, and cooker schema churn, and breaks `.avfx` v5 compatibility for a capability `VfxHost::registerTextureRgba8` already exposes cleanly.
2. **Add a new C ABI `atlantis_vfx_register_program_with_texture_map` entry point:** Rejected — duplicates slot binding across C ABI/P/Invoke/C++ `VfxHost` when patching the exact 4-byte `textureSlotIndex` field in memory is self-contained, zero-ABI-cost, and works identically against `HeadlessVfxView` and live Vulkan `VfxHost`.
3. **Require external NuGet image libraries (e.g., SkiaSharp / ImageSharp) for PNG decoding:** Rejected — violates Atlantis's strict `allowed_packages.txt` policy when `UiPngDecoder` already exists in `Atlantis.Engine` and `.atex` v3 `Rgba8` is a 40-byte raw RGBA8 header.
