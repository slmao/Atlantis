# Spec 0316: VFX Texture Atlas & Material Texture Pipeline (`.png` / `.atex` Staging, Studio Picker & Flipbook Preview, Runtime Auto-Upload & Lifecycle)

- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Date:** 2026-12-26
- **Related Plan(s):** [Plan 0316](../plans/0316-vfx-texture-atlas-and-material-texture-pipeline.md)
- **Related Spec(s):** [Spec 0038](0038-bc7-texture-cooking.md), [Spec 0045](0045-texture-mipmaps.md), [Spec 0285](0285-vfx-f2-soft-particles-flipbook-ribbons.md), [Spec 0298](0298-vfx-v1r1-asset-safety-and-coauthoring.md), [Spec 0304](0304-vfx-editor-studio-redesign.md), [Spec 0310](0310-vfx-project-packaging-release-check-and-publish-integration.md), [Spec 0312](0312-vfx-runtime-package-loader-and-ruins-adventure-integration.md), [Spec 0314](0314-vfx-scene-editor-coediting-and-vfx-emitter-component.md)
- **Related ADR(s):** [ADR 0350](../adr/0350-vfx-runtime-texture-slot-rebinding-and-package-staging.md) (Accepted; extends ADR 0322, ADR 0327, ADR 0344, ADR 0346)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Problem Statement

Native `VfxHost` (`src/runtime/src/vfx_host.cpp`) and all 6 VFX shaders (`vfx_particle`, `vfx_particle_soft`, `vfx_ribbon`, `vfx_ribbon_soft`, `vfx_mesh`, `vfx_gpu_particle`) already implement full RGBA8 texture upload (`registerTextureRgba8`), lazy GPU staging, linear/nearest sampler selection, Flipbook UV animation with temporal cross-fade (`flipbookBlend`), soft depth intersection fading (`softFadeMeters`), and explicit teardown (`releaseTexture`). However, the end-to-end project asset pipeline is still disconnected:

1. **No project texture asset binding in `.vfx.json`:** `VfxEmitterModel` only exposes a raw `uint TextureSlotIndex`, with no project-relative texture path (`.png` / `.atex`), catalog `type=texture` GUID, or sampler filter choice.
2. **Logical slot vs. generational handle mismatch at runtime:** `VfxHost::registerTextureRgba8` returns an opaque generational `VfxTextureHandle` (`uint32` with non-zero high generation bits). Any static integer slot index (`1, 2, 3`) baked into `.avfx` fails `isValidTextureHandle(slot)` and silently falls back to built-in 1×1 white unless rebound to live runtime handles.
3. **No dependency validation, staging, or isolated publish verification for VFX textures:** `VfxPackageBuilder` and `release-check --isolated-package` do not validate referenced `.png`/`.atex` assets, enforce Desktop/Mobile texture dimension budgets, stage textures inside `cooked/vfx_package/textures/`, or hash them into `DependencyDigest`.
4. **No VFX Studio texture picker or Flipbook grid preview:** `VfxInspectorPanel` has no controls for selecting project `.png`/`.atex` textures, previewing thumbnails with a Flipbook `Cols × Rows` grid overlay, or editing `ProceduralShape`, `FlipbookCols/Rows/FPS/Blend`, `TextureNearestFilter`, and `SoftFadeMeters`.
5. **No automatic runtime upload & lifetime management in `VfxPackageLoader`:** Games loading a `atlantis.vfx_package/1` bundle must manually decode textures, upload them via `IVfxView`, and cannot rebind compiled `.avfx` programs to those runtime handles cleanly.

## Goals

1. **G1 — Backward-Compatible Authoring Texture Bindings (`Atlantis.Vfx.Authoring`):** Add optional `textureAssetPath` (project-relative `.png` / `.atex`), `textureAssetGuid` (catalog `type=texture` canonical GUID), and `textureNearestFilter` (`bool`) on `VfxEmitterModel`, preserving bit-identical serialization and `ComputeSemanticHash()` for existing texture-less `.vfx.json` assets; expose transactional Undo/Redo/Selective-Undo editing (`CommitTextureBindingEdit` + `proceduralShape`, `flipbookFps`, `textureNearestFilter` in `VfxModuleRegistry` / `VfxAuthoringSession`).
2. **G2 — Pure-Managed `.png` & `.atex` (v3 RGBA8) Validation, Canonical Slot Allocation, Staging & Isolated Release Check (`Atlantis.Vfx.Authoring`):** Validate all referenced `.png` (8-bit Gray/RGB/GA/RGBA) and `.atex` (schema v3 `TextureDataLayout::Rgba8`, exact 40 B header + mip-chain size check) assets, enforce Desktop (`<= 2048×2048`) and Mobile (`<= 1024×1024`) dimension budgets, warn on Flipbook grid non-divisibility, deterministically deduplicate and assign canonical logical slots `1..63` into compiled `.avfx` binaries, stage self-contained files under `<packageOut>/textures/`, emit additive `textures` metadata in `vfx_package.manifest.json` & `vfx_dependencies.json` (folding texture SHA-256s into `DependencyDigest`), and verify everything inside `VerifyIsolatedPackage` (`release-check --isolated-package`).
3. **G3 — Zero-Authoring Runtime Auto-Upload, `.avfx` v5 Slot Rebinding & Transactional Teardown (`Atlantis.Engine`):** Extend `VfxPackageLoader` / `LoadedVfxPackage` (still strictly zero `Atlantis.Vfx.Authoring` reference, zero NuGet, zero P/Invoke) to parse additive `textures`, verify path containment/size/SHA-256, decode `.png` (via existing `UiPngDecoder`) and `.atex` v3 RGBA8, upload via `IVfxView.UploadTextureRgba8(..., nearestFilter)`, rebind emitter `textureSlotIndex` fields in `.avfx` v5 bytes in memory from logical slots `1..63` to live generational `VfxTextureHandle.Value` prior to `RegisterProgramAvfx`, roll back **both** programs and textures on any partial failure, and idempotently release all programs then all textures in `LoadedVfxPackage.Dispose()`.
4. **G4 — VFX Studio Texture Picker & Live Flipbook Thumbnail Grid Preview (`Atlantis.Editor.Model` + `Atlantis.Editor`):** Discover project `.png`/`.atex` textures (`assets/vfx/textures/**`, `assets/textures/**`, and catalog `type=texture` entries), wire project texture/mesh discovery into `VfxEditorWorkspaceModel` & `MainWindow.ProjectWorkflow.cs`, and add a **"TEXTURE & FLIPBOOK ATLAS"** card in `VfxInspectorPanel` featuring a project texture dropdown picker, live Avalonia `WriteableBitmap` thumbnail preview (for both `.png` and `.atex`!) with a drawn Flipbook `Cols × Rows` grid overlay and dimension/budget status pill, plus `ProceduralShape`, `FlipbookCols`, `FlipbookRows`, `FlipbookFps`, `FlipbookBlend`, `TextureNearestFilter`, and `SoftFadeMeters` controls.
5. **G5 — Official `RuinsAdventure` Textured Flipbook & Soft Ribbon Proof + Live Vulkan `VVL=0` Verification:** Add original deterministic procedurally generated RGBA8 sprite-sheet PNGs (`rune_spark_4x2.png` 128×64 4×2 Flipbook & `trail_beam.png` 64×32 soft energy ribbon) to `examples/csharp/RuinsAdventure/assets/vfx/textures/`, wire them into `crystal_pickup.vfx.json` (Flipbook 4×2 cross-fade + Soft Depth Fade) and `player_trail.vfx.json` (Textured Soft Ribbon), and verify end-to-end packaging, isolated `release-check`, deleted-source `atlantis_project publish`, and live Vulkan rendering (`EnableValidationLayers = true`, `VVL=0`, zero handle leaks on `Dispose`).

## Non-Goals

- **Zero C++ / Vulkan / Shader / RHI / RenderGraph / C ABI / `.avfx` v5 format changes.** Native `VfxHost` and all 6 shaders already support uploaded RGBA8 textures, linear/nearest samplers, Flipbook cross-fade, and Soft Particles/Ribbons.
- **Zero NuGet package additions** (`allowed_packages.txt` untouched) and **zero `Atlantis.Vfx.Authoring` reference in `Atlantis.Engine.csproj`**.
- **No BC7 GPU-block decoding or BC7 upload in `VfxHost`:** `.atex` schema v3 `TextureDataLayout::Bc7` (`dataLayout == 1`) and `LookLutRgba16Float` (`dataLayout == 2`) are rejected cleanly with an actionable diagnostic (`UnsupportedAtexDataLayout`) rather than silently falling back to white; supporting compressed BC7 VFX textures in `VfxHost` is a separate future C++/RHI spec if needed.
- **No incremental PNG mtime invalidation change in native `src/tools/project_cli/src/project_cli.cpp`:** `atlantis_project publish` already packages VFX with `CookCacheMode::FreshNoStamp` and preserves `cooked/vfx_package/textures/*` inside published bundles; `atlantis_project build` cache-stamp expansion for `.png`/`.atex` mtimes is kept out of this pure-managed milestone to avoid C++ rebuild churn (can be added as a tiny follow-up if requested).
- **No procedural texture painter or atlas packer GUI** inside VFX Studio (Studio selects and previews existing project `.png`/`.atex` assets).

## Requirements

### R1 — Authoring Document & Transactional Co-Editing (`Atlantis.Vfx.Authoring`)
1. Add three backward-compatible optional properties to `VfxEmitterModel` (`VfxDocument.cs`):
   - `[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? TextureAssetPath { get; set; }`
   - `[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? TextureAssetGuid { get; set; }`
   - `[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool TextureNearestFilter { get; set; }`
   - Copy all three in `VfxEmitterModel.Clone()`. Existing `.vfx.json` files without texture bindings serialize byte-identically and retain identical `ComputeSemanticHash()`.
2. `VfxBinaryCompiler.Validate` enforces:
   - `TextureSlotIndex <= 63` (error `OutOfRange` above 63, reserving headroom inside `VfxHost::kMaxTextures == 128`).
   - If `TextureAssetGuid` is non-empty: canonical lowercase 8-4-4-4-12 non-zero GUID (error `InvalidTextureAssetGuid` otherwise).
   - If `TextureAssetPath` is non-empty: safe forward-slash relative path (`VfxPackageBuilder.IsSafeRelativePath`) ending in `.png` or `.atex` (error `InvalidTextureAssetPath` otherwise).
   - If both `TextureAssetPath` and `TextureAssetGuid` are set on the same emitter: error `AmbiguousTextureBinding`.
   - If `TextureAssetPath` or `TextureAssetGuid` is set while `ProceduralShape != VfxProceduralKind.Texture`: warning `TextureWithProceduralMask` (shaders intentionally multiply texture × procedural mask; warning notifies artist if unintended).
3. Register `proceduralShape` (`int`, `0..3`), `flipbookFps` (`float`, `0..120`), and `textureNearestFilter` (`int`, `0|1`) in `VfxModuleRegistry` and `VfxAuthoringSession` (`ReadFieldValue`, `TryApplyFieldSet`).
4. Add `VfxAuthoringSession.CommitTextureBindingEdit(...)`: atomic, revision-checked, lock/scope-enforced transaction updating `TextureAssetPath` and `TextureAssetGuid` (and optionally switching `ProceduralShape` to `Texture` when binding a texture), recording typed `VfxFieldChange` (`OldText`/`NewText`) entries fully supported by linear Undo/Redo and Selective Undo (`TryInspectFieldOverlap` & `TryApplyAtomicRevert`).

### R2 — Pure-Managed `.png` / `.atex` Codec, Dependency Validation, Staging & Isolated Release Check (`Atlantis.Vfx.Authoring`)
1. Add `VfxTextureCodec` (`src/csharp/Atlantis.Vfx.Authoring/VfxTextureCodec.cs`, zero NuGet):
   - `TryInspect(ReadOnlySpan<byte> bytes, string fileNameOrPath, out VfxTextureInfo info, out string? errorCode, out string? errorMessage)` and `TryDecodeRgba8(...)` supporting:
     - **8-bit PNG (`.png`):** Grayscale (`0`), RGB (`2`), Gray+Alpha (`4`), RGBA (`6`), non-interlaced, `1 <= width, height <= 2048`.
     - **Atlantis Cooked Texture (`.atex`):** exact `texture_artifact.cpp` 40-byte LE header (`ATLTEX\0\0`, `schemaVersion == 3`, `1 <= width, height <= 2048`, `format in {0,1}`, `1 <= mipCount <= fullMipChainLength`, `pixelDataOffset == 40`, `dataLayout == 0 (Rgba8)`, exact `40 + mipChainBytes == bytes.Length`), returning `UnsupportedAtexDataLayout` when `dataLayout != 0` (`Bc7` or `LookLutRgba16Float`). Level 0 RGBA8 pixels occupy `bytes[40 .. 40 + width * height * 4]`.
2. Extend `VfxCatalogAssetBrowser` with `LoadTextures(string catalogPath)` (`type is "texture" or "texture2d"`) and `DiscoverProjectTextures(string? projectRoot, string? catalogPath)` returning deterministically sorted `VfxProjectTextureEntry` items from `<projectRoot>/assets/vfx/textures/**`, `<projectRoot>/assets/textures/**`, and catalog `type=texture` entries.
3. Extend `VfxPackageBuilder`:
   - Resolve every emitter's `TextureAssetPath` (strictly contained inside project root, checking `<root>/<path>` and `<root>/assets/<path>`) or `TextureAssetGuid` (against source catalog `type=texture`, and against cooked catalog `.atex` when `--cooked-catalog` is supplied, raising `UnresolvedTextureGuid` / `MissingCookedTextureDependency` / `MissingTextureAsset` / `InvalidTextureAsset` / `UnsupportedAtexDataLayout` on failure).
   - Enforce texture budgets:
     - Desktop: `width <= 2048 && height <= 2048` (`TextureDimensionExceeded`), unique staged texture slots `<= 63` (`TooManyPackageTextures`).
     - Mobile (`--tier mobile`): `width <= 1024 && height <= 1024` (`MobileTextureBudgetExceeded`), total uncompressed staged RGBA8 VRAM `<= 16 MiB` (`MobileTextureBudgetExceeded`).
     - Flipbook divisibility: when `FlipbookCols > 1 || FlipbookRows > 1`, emit warning `FlipbookAtlasNotDivisible` if `width % FlipbookCols != 0 || height % FlipbookRows != 0`.
   - Deterministically deduplicate resolved textures by `(sha256, nearestFilter)` and assign canonical logical `slotIndex` values `1..63` (avoiding any legacy manual numeric `TextureSlotIndex` used by emitters without `TextureAssetPath`/`TextureAssetGuid` in the same package). Clone documents in memory with assigned `TextureSlotIndex` before compiling `.avfx` v5 binaries so authored `.vfx.json` files remain untouched.
   - Stage unique texture files atomically into `<outputDirectory>/textures/tex_<slot:D2>_<sha8>.<ext>` and clean stale files in `<outputDirectory>/textures/` during `BuildPackage`.
   - Emit additive `"textures": [VfxPackageTextureEntry]` in `vfx_package.manifest.json` (`atlantis.vfx_package/1`, omitted/empty when zero staged textures) and enriched texture metadata in `vfx_dependencies.json` (`atlantis.vfx_dependencies/1`).
   - Update `ComputeDependencyDigest(effects, textures)`: identical output to Spec 0310/0312 when `textures` is null/empty; appends deterministic `tex=<slot>|<relativeTexturePath>|<sha256>|<w>x<h>|nearest=<0|1>\n` lines sorted by `SlotIndex` when non-empty.
   - Extend `VerifyIsolatedPackage` (`release-check --isolated-package`) to verify every staged texture entry: safe relative path inside package, `.png`/`.atex` extension, file existence, exact byte length & SHA-256 match, valid decode & matching dimensions, tier dimension/VRAM budget, unique `slotIndex` in `1..63`, `DependencyDigest` parity, and manifest↔dependencies cross-consistency.

### R3 — Zero-Authoring Runtime Texture Decoding, `.avfx` v5 Slot Rebinding & Lifecycle (`Atlantis.Engine`)
1. Add `VfxTextureDecoder` (`src/csharp/Atlantis.Engine/VfxTextureDecoder.cs`, pure managed, zero NuGet, zero Authoring reference): decodes `.png` via existing `UiPngDecoder.TryDecodeRgba8` and `.atex` schema v3 `Rgba8` via exact 40-byte header + Level 0 extraction, rejecting invalid dimensions (`> 2048`), truncated/corrupt payloads, or non-RGBA8 `.atex` layouts.
2. Add `VfxAvfxTextureSlotRebinder` (`src/csharp/Atlantis.Engine/VfxPackageLoader.cs` or dedicated internal helper): walks the exact `.avfx` v5 binary layout (32 B header → docId + bounds → `paramCount` parameters → `emitterCount` emitters, locating each emitter's 4-byte LE `textureSlotIndex` at fixed offset `+480` after `emitter.id` and advancing cleanly across F2 32 B + F3 16 B + `subEmitterCount * 20` B + F4 64 B + F5 24 B, asserting exact end-of-stream `pos == bytes.Length`) and patches every emitter's `textureSlotIndex` from logical slot `1..63` to `uploadedTextures[slot].Value` in a cloned byte array. Fails fast with `InvalidDataException` on malformed `.avfx` bytes or if a staged-texture package leaves an unmapped non-zero logical slot referenced by `effect.TextureSlots`.
3. Extend `VfxPackageCatalog` with `IReadOnlyList<VfxPackageTextureMetadata> Textures` and `TryGetTexture(uint slotIndex, out VfxPackageTextureMetadata? entry)` (missing `"textures"` in older Spec 0312 manifests defaults cleanly to empty list).
4. Extend `VfxPackageLoader.LoadAndRegister(IVfxView vfx, string packageDirectory, bool verifySha256 = true)`:
   - Verifies path containment, file existence, byte length, and SHA-256 of every staged texture, decodes to RGBA8, validates decoded `width`/`height` match manifest metadata, and calls `vfx.UploadTextureRgba8((uint)w, (uint)h, rgba, tex.NearestFilter)`.
   - Reads and SHA-256-verifies each `.avfx` artifact on disk, rebinds logical texture slots to live generational `VfxTextureHandle.Value` handles in memory, and registers via `vfx.RegisterProgramAvfx(reboundBytes)`.
   - **Transactional rollback:** On any failure at any step, releases all previously registered `VfxProgramHandle`s and all previously uploaded `VfxTextureHandle`s before rethrowing.
5. Extend `LoadedVfxPackage`:
   - Exposes `int TextureCount` and `bool TryGetTexture(uint slotIndex, out VfxTextureHandle handle)`.
   - `Dispose()` idempotently releases all registered programs FIRST, then releases all uploaded `VfxTextureHandle`s via `_vfx.ReleaseTexture(handle)`.

### R4 — VFX Studio Texture Slot Picker & Flipbook Thumbnail Grid Preview (`Atlantis.Editor.Model` + `Atlantis.Editor`)
1. `VfxEditorWorkspaceModel` (`Atlantis.Editor.Model`):
   - Adds `string? ProjectRoot`, `IReadOnlyList<VfxProjectTextureEntry> ProjectTextures`, `int LoadProjectTextures(string projectRoot, string? catalogPath = null)`, `ResolveEmitterTextureFilePath(VfxEmitterModel emitter)`.
   - Automatically calls `LoadProjectTextures` (and `LoadCatalogMeshes` if catalog exists) from `StartLoopbackServer(projectRoot, ...)` and `OpenOrActivateProjectFile(...)`.
   - Adds transactional edit helpers: `CommitTextureBinding(emitterId, relativePath, catalogGuid, autoSetTextureMode = true)`, `CommitProceduralShape(emitterId, shape)`, `CommitFlipbookSettings(emitterId, cols, rows, fps, blend)`, `CommitTextureNearestFilter(emitterId, nearest)`.
2. `VfxInspectorPanel` (`Atlantis.Editor`):
   - Adds **"TEXTURE & FLIPBOOK ATLAS"** card in the **Properties** subtab:
     - `ProceduralShape` selector (`Texture`, `SoftRadialGlow`, `SparkStreak`, `SoftSmokePuff`).
     - Project texture picker `ComboBox` listing `(None / 1×1 White)` plus all discovered `.png`/`.atex` project & catalog textures (`DisplayName · W×H [PNG|ATEX|GUID]`), with `Refresh` and `Clear` mini-chips.
     - Live `96×96` thumbnail preview surface (dark checkered background + decoded `WriteableBitmap` supporting **both `.png` and `.atex` v3 RGBA8**) overlaid with a cyan Flipbook `Cols × Rows` grid canvas whenever `Cols > 1 || Rows > 1`, plus metadata/warning readout (`W×H · C×R cells (cellW×cellH px)` and amber warnings for non-divisible grid or `> 1024px` mobile budget).
     - Controls for `Flipbook Cols` (`1..16`), `Flipbook Rows` (`1..16`), `Flipbook FPS` (`0..60`), `Flipbook Cross-Fade` checkbox, `Nearest Filter` checkbox, and `Soft Depth Fade (m)` slider (`0.0..4.0`).
3. `MainWindow.ProjectWorkflow.cs`:
   - Ensures opening `VfxEditorWindow` under a standalone `--project` loads project textures and catalog meshes immediately on `_vfxWorkspace`.

### R5 — Official `RuinsAdventure` Textured VFX Assets & Live Vulkan `VVL=0` Proof
1. Add two original deterministic procedurally generated RGBA8 sprite-sheet PNGs under `examples/csharp/RuinsAdventure/assets/vfx/textures/`:
   - `rune_spark_4x2.png` (`128×64`, 4×2 Flipbook animated golden crystal burst frames, 32×32 per cell).
   - `trail_beam.png` (`64×32`, soft glowing cyan energy ribbon gradient with bright core and soft vertical feathering).
   - Document both in `examples/csharp/RuinsAdventure/ASSET_LICENSES.md` as CC0-1.0 / Atlantis Project original assets.
2. Update `examples/csharp/RuinsAdventure/assets/vfx/crystal_pickup.vfx.json` (bind `assets/vfx/textures/rune_spark_4x2.png`, `proceduralShape: "texture"`, `flipbookCols: 4`, `flipbookRows: 2`, `flipbookFps: 18`, `flipbookBlend: true`, `softFadeMeters: 0.35`) and `examples/csharp/RuinsAdventure/assets/vfx/player_trail.vfx.json` (bind `assets/vfx/textures/trail_beam.png`, `proceduralShape: "texture"`, `softFadeMeters: 0.25`), keeping all 5 `RuinsAdventure` effects 100% Desktop AND Mobile budget compliant.
3. Verify live Vulkan execution (`Atlantis.Engine.Tests live-vfx-package` with `EnableValidationLayers = true`, `VVL=0`), verifying `package.TextureCount == 2`, valid generational `VfxTextureHandle`s, Flipbook + Soft Particle + Textured Ribbon rendering, and clean `ReleaseTexture` teardown on `Dispose()`.

## Architectural Impact

**Yes** — extends the `atlantis.vfx/1` authoring emitter schema (additive optional fields), extends `atlantis.vfx_package/1` and `atlantis.vfx_dependencies/1` with self-contained staged texture artifacts (`textures/`) and digest coverage, and defines runtime in-memory `.avfx` v5 logical-slot-to-generational-handle rebinding inside zero-authoring `Atlantis.Engine.VfxPackageLoader`. Recorded in [ADR 0350](../adr/0350-vfx-runtime-texture-slot-rebinding-and-package-staging.md). Zero C++, Vulkan, shader, RHI, C ABI, `.avfx` v5 binary schema, `Atlantis.Engine.csproj`, or NuGet changes.

## Risks & Mitigations

- **Existing Spec 0310 raw-slot tests (`TextureSlotIndex = 3u` without path/GUID):** *Mitigation:* Emitters with non-zero `TextureSlotIndex` and null `TextureAssetPath`/`TextureAssetGuid` preserve their raw slot index untouched, and canonical auto-allocation (`1..63`) skips any manually reserved raw slots in the same package.
- **Backward compatibility of Spec 0312 packages & `ComputeDependencyDigest`:** *Mitigation:* `textures` is optional when deserializing `vfx_package.manifest.json`, and `ComputeDependencyDigest` produces the exact Spec 0310/0312 hash whenever `textures` is empty.
- **`.avfx` v5 binary layout drift in `VfxAvfxTextureSlotRebinder`:** *Mitigation:* Exact bounds-checked binary walker asserts `pos == bytes.Length` and is verified by unit tests covering multi-parameter, multi-emitter, sub-emitter, F4, and F5 `.avfx` binaries compiled by `VfxBinaryCompiler`, plus live C++ `VfxHost::registerProgramAvfx` decoding on Vulkan.
- **Partial load failure leaking GPU textures:** *Mitigation:* `VfxPackageLoader.LoadAndRegister` wraps texture upload and program registration in a single transactional `try/catch` that releases every uploaded texture and registered program on any error, verified by dedicated fault-injection tests.
