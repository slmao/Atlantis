# Plan 0316: VFX Texture Atlas & Material Texture Pipeline

- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Date:** 2026-12-26
- **Spec:** [Spec 0316](../specs/0316-vfx-texture-atlas-and-material-texture-pipeline.md)
- **ADR:** [ADR 0350](../adr/0350-vfx-runtime-texture-slot-rebinding-and-package-staging.md) (Accepted)

## Milestones & Ordered Task Breakdown

### M1 — Authoring Model, `.png`/`.atex` Codec, Transactional Edits & Packager (`Atlantis.Vfx.Authoring`)
1. Add `VfxTextureCodec.cs` (`VfxTextureInfo`, `TryInspect`, `TryDecodeRgba8`) supporting 8-bit PNG (Gray/RGB/GA/RGBA) and Atlantis cooked `.atex` schema v3 `Rgba8` (40 B header + exact mip-chain verification + Level 0 extraction; explicit `UnsupportedAtexDataLayout` for BC7/LUT).
2. Extend `VfxEmitterModel` in `VfxDocument.cs` with additive optional `TextureAssetPath`, `TextureAssetGuid`, and `TextureNearestFilter` (omitted when null/default for bit-identical existing JSON & `ComputeSemanticHash`), plus `Clone()`.
3. Update `VfxBinaryCompiler.Validate` (`TextureSlotIndex <= 63`, `InvalidTextureAssetGuid`, `InvalidTextureAssetPath`, `AmbiguousTextureBinding`, warning `TextureWithProceduralMask`).
4. Extend `VfxModuleRegistry.cs` and `VfxAuthoringSession.cs` with `proceduralShape`, `flipbookFps`, `textureNearestFilter`, and transactional `CommitTextureBindingEdit(...)` (wired into linear Undo/Redo and Selective Undo `TryInspectFieldOverlap` / `TryApplyAtomicRevert`).
5. Extend `VfxCatalogAssetBrowser` (`VfxBatchVerifier.cs`) with `LoadTextures` and `DiscoverProjectTextures` (`VfxProjectTextureEntry`).
6. Extend `VfxPackageBuilder.cs`:
   - Resolve & validate `.png` and `.atex` (source path & catalog `type=texture` + cooked `.atex` parity), enforce Desktop (`<= 2048`) / Mobile (`<= 1024`, `<= 16 MiB` RGBA8) texture budgets and Flipbook grid divisibility warnings.
   - Deterministically deduplicate textures by `(sha256, nearestFilter)` and allocate canonical logical slots `1..63` (avoiding explicit legacy raw slots) into cloned documents prior to `.avfx` compilation.
   - Stage textures atomically under `<outputDir>/textures/tex_<slot:D2>_<sha8>.<ext>` (cleaning stale staged files), emit additive `VfxPackageTextureEntry` array in `vfx_package.manifest.json` & enriched `VfxTextureSlotDependencyEntry` in `vfx_dependencies.json`, fold staged textures into `ComputeDependencyDigest` (unchanged when empty), and verify everything in `VerifyIsolatedPackage`.

### M2 — Zero-Authoring Runtime Decoder, `.avfx` v5 Slot Rebinder & `VfxPackageLoader` (`Atlantis.Engine`)
1. Add `VfxTextureDecoder.cs` in `Atlantis.Engine` (pure managed, zero NuGet, zero Authoring reference): delegates `.png` to existing `UiPngDecoder.TryDecodeRgba8` and decodes `.atex` schema v3 `Rgba8` Level 0 directly.
2. Extend `VfxPackageLoader.cs`:
   - Add `VfxPackageTextureMetadata`, `VfxPackageCatalog.Textures` / `TryGetTexture`, and manifest parsing for optional `"textures"` (path-containment, extension, slot range `1..63`, dimension bounds `1..2048`).
   - Add bounds-checked `RebindAvfxTextureSlots` walking `.avfx` v5 header/params/emitters to patch each emitter's `+480` `textureSlotIndex` from logical slot `1..63` to live generational `VfxTextureHandle.Value` in memory while asserting exact byte consumption.
   - Update `LoadAndRegister` to verify/decode/upload all staged textures, rebind `.avfx` bytes before `RegisterProgramAvfx`, and roll back **both** programs and textures on any exception.
   - Update `LoadedVfxPackage` with `TextureCount`, `TryGetTexture(uint slotIndex, out VfxTextureHandle)`, and `Dispose()` releasing all programs first then all uploaded textures idempotently.

### M3 — VFX Studio Texture Slot Picker & Flipbook Thumbnail Grid Preview (`Atlantis.Editor.Model` + `Atlantis.Editor`)
1. Extend `VfxEditorWorkspaceModel.cs` with `ProjectRoot`, `ProjectTextures`, `LoadProjectTextures`, `ResolveEmitterTextureFilePath`, auto-discovery in `StartLoopbackServer` / `OpenOrActivateProjectFile`, and transactional helpers (`CommitTextureBinding`, `CommitProceduralShape`, `CommitFlipbookSettings`, `CommitTextureNearestFilter`).
2. Wire `MainWindow.ProjectWorkflow.cs` (`OpenVfxEditorWindow`) to load project textures and catalog meshes onto `_vfxWorkspace` when opening VFX Studio in a standalone project.
3. Add the **"TEXTURE & FLIPBOOK ATLAS"** card in `VfxInspectorPanel.cs` (Properties subtab): `ProceduralShape` selector, project texture picker dropdown with `Refresh`/`Clear`, live `96×96` dark-checkerboard `WriteableBitmap` thumbnail preview (`.png` + `.atex`) with drawn cyan Flipbook `Cols × Rows` grid overlay & dimension/budget status text, plus `FlipbookCols`, `FlipbookRows`, `FlipbookFps`, `FlipbookBlend`, `TextureNearestFilter`, and `SoftFadeMeters` controls.

### M4 — Official `RuinsAdventure` Textured Assets, Unit/Editor/Live-Vulkan Tests & Release Verification
1. Add deterministic original RGBA8 PNG sprite sheets `examples/csharp/RuinsAdventure/assets/vfx/textures/rune_spark_4x2.png` (128×64, 4×2 Flipbook) and `trail_beam.png` (64×32, soft energy ribbon), record both in `examples/csharp/RuinsAdventure/ASSET_LICENSES.md`, and bind them in `crystal_pickup.vfx.json` and `player_trail.vfx.json`.
2. Add comprehensive tests in:
   - `tests/csharp/Atlantis.Vfx.Tests/Program.cs` (codec `.png` + `.atex` v3 RGBA8 + BC7 rejection, authoring validation & selective undo, `VfxPackageBuilder` deduplication/staging/mobile budget/digest tampering/isolated `release-check`, `RuinsAdventure` textured packaging).
   - `tests/csharp/Atlantis.Engine.Tests/Program.cs` (pure-runtime `.png` & `.atex` v3 decoding, `.avfx` v5 multi-emitter/sub-emitter slot rebinding, transactional rollback releasing textures on fault, `Dispose` idempotent cleanup, `live-vfx-package` live Vulkan `VVL=0` verification asserting `TextureCount == 2` and real textured Flipbook + Soft Ribbon rendering).
   - `src/editor_app/tests/Atlantis.Editor.Tests/VfxEditorTests.cs` (project texture discovery, transactional texture binding & flipbook edits + Undo/Redo/Selective Undo, `VfxTextureCodec` decode on `.png`/`.atex`).
3. Update `docs/specs/README.md` with Spec 0316 row upon approval and verify deleted-source isolated `atlantis_project publish` + zero stray `bin`/`obj`.

## File List (Hard Ceiling)

### Docs
- `docs/specs/0316-vfx-texture-atlas-and-material-texture-pipeline.md`
- `docs/plans/0316-vfx-texture-atlas-and-material-texture-pipeline.md`
- `docs/adr/0350-vfx-runtime-texture-slot-rebinding-and-package-staging.md`
- `docs/specs/README.md`

### Managed Authoring (`Atlantis.Vfx.Authoring`)
- `src/csharp/Atlantis.Vfx.Authoring/VfxTextureCodec.cs` *(new)*
- `src/csharp/Atlantis.Vfx.Authoring/VfxDocument.cs`
- `src/csharp/Atlantis.Vfx.Authoring/VfxBinaryCompiler.cs`
- `src/csharp/Atlantis.Vfx.Authoring/VfxModuleRegistry.cs`
- `src/csharp/Atlantis.Vfx.Authoring/VfxAuthoringSession.cs`
- `src/csharp/Atlantis.Vfx.Authoring/VfxBatchVerifier.cs`
- `src/csharp/Atlantis.Vfx.Authoring/VfxPackageBuilder.cs`

### Managed Runtime (`Atlantis.Engine`)
- `src/csharp/Atlantis.Engine/VfxTextureDecoder.cs` *(new)*
- `src/csharp/Atlantis.Engine/VfxPackageLoader.cs`

### Editor Model & Studio UI (`Atlantis.Editor.Model`, `Atlantis.Editor`)
- `src/editor_app/Atlantis.Editor.Model/VfxEditor/VfxEditorWorkspaceModel.cs`
- `src/editor_app/Atlantis.Editor/VfxEditor/VfxInspectorPanel.cs`
- `src/editor_app/Atlantis.Editor/MainWindow.ProjectWorkflow.cs`

### Official Sample (`RuinsAdventure`)
- `examples/csharp/RuinsAdventure/assets/vfx/textures/rune_spark_4x2.png` *(new)*
- `examples/csharp/RuinsAdventure/assets/vfx/textures/trail_beam.png` *(new)*
- `examples/csharp/RuinsAdventure/assets/vfx/crystal_pickup.vfx.json`
- `examples/csharp/RuinsAdventure/assets/vfx/player_trail.vfx.json`
- `examples/csharp/RuinsAdventure/ASSET_LICENSES.md`

### Tests
- `tests/csharp/Atlantis.Vfx.Tests/Program.cs`
- `tests/csharp/Atlantis.Engine.Tests/Program.cs`
- `src/editor_app/tests/Atlantis.Editor.Tests/VfxEditorTests.cs`

## Verification Checklist (Mapped to Spec 0316 Requirements)

- [x] **R1 / R2 (`Atlantis.Vfx.Tests`):** Build & run `tests/csharp/Atlantis.Vfx.Tests` out-of-tree (`-c Release -warnaserror -nr:false --artifacts-path build/csharp_extra`) — all existing + new `.png`/`.atex` codec, validation, selective-undo, packaging, staging, mobile budget, digest tamper, and isolated `release-check` tests pass (`208/208`: `90 + 30 + 11 + 77`).
- [x] **R3 / R5 (`Atlantis.Engine.Tests`):** Build & run `vfx-headless`, `scene-physics-headless`, `ruins-adventure-headless`, and live Vulkan `live-vfx-package` (`EnableValidationLayers = true`, **`VVL=0`**, verifying `package.EffectCount == 6`, `package.TextureCount == 2`, generational `VfxTextureHandle` upload/rebind, textured Flipbook + Soft Ribbon rendering, and clean `ReleaseTexture` teardown).
- [x] **R4 (`Atlantis.Editor.Tests` + `--vfx-smoke`):** Build & run `src/editor_app/tests/Atlantis.Editor.Tests --repo <worktree>` (`1953/1953`) and `Atlantis.Editor --vfx-smoke` — all existing + new Studio texture picker, thumbnail decode (`.png` & `.atex`), Flipbook grid, and Undo/Redo tests pass.
- [x] **R2 / R3 / R5 (Isolated Publish Proof):** Ran `atlantis_project publish --target windows` on a temporary copy of `examples/csharp/RuinsAdventure`, deleted the source project copy completely, verified `cooked/vfx_package/textures/*.png` (`tex_01_9504384a.png`, `tex_02_e249cf98.png`) exist with zero authoring leaks, passed `Atlantis.Vfx.Cli release-check --isolated-package --tier desktop` & `--tier mobile`, and executed the relocated published `RuinsAdventure.exe` for 120 frames on live Vulkan (`VVL=0`).
- [x] **Boundary & Hygiene Checks:** Zero `Atlantis.Vfx.Authoring` reference in `Atlantis.Engine.csproj`, zero `allowed_packages.txt` diff, zero C++/shader/C ABI diff, `STRAY_BIN_OBJ=0`.
